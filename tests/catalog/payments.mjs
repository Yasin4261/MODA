import assert from 'node:assert/strict'
import { createHmac, randomUUID } from 'node:crypto'
import { appendFile, mkdir, writeFile } from 'node:fs/promises'
import { Pool } from 'pg'
import { chromium } from 'playwright'
import { signInPage } from './mfa.mjs'

const baseURL = 'http://storefront'
const slug = process.env.MODA_TEST_SLUG
assert.ok(slug && /^[a-z0-9-]+$/.test(slug), 'Set MODA_TEST_SLUG to the two-seller fixture from journey.mjs')
const runId = slug + '-' + Date.now().toString(36) + '-' + randomUUID().slice(0, 8)
const headers = { 'X-Moda-Request': '1' }
const password = 'Local-checkout-password-1!'
const paymentsKey = process.env.PAYMENTS_KEY
const webhookSecret = process.env.PAYMENT_WEBHOOK_SECRET
assert.ok(paymentsKey, 'PAYMENTS_KEY is required for internal local payment tests')
assert.ok(webhookSecret && Buffer.byteLength(webhookSecret) >= 32, 'PAYMENT_WEBHOOK_SECRET must contain at least 32 bytes')
const requestTimeoutMs = 15000
const progressPath = '/teststate/payments-progress.log'
async function testFetch(url, options = {}) {
  return fetch(url, { ...options, signal: options.signal ?? AbortSignal.timeout(requestTimeoutMs) })
}
function timedRequest(page) {
  const request = page.request
  return {
    get: (url, options = {}) => request.get(url, { timeout: requestTimeoutMs, ...options }),
    post: (url, options = {}) => request.post(url, { timeout: requestTimeoutMs, ...options }),
    put: (url, options = {}) => request.put(url, { timeout: requestTimeoutMs, ...options }),
  }
}
async function responseJsonWithTimeout(response, label) {
  let timeout
  let timedOut = false
  try {
    return await Promise.race([
      response.json(),
      new Promise((_, reject) => {
        timeout = setTimeout(() => {
          timedOut = true
          reject(new Error('response body timeout'))
        }, requestTimeoutMs)
      }),
    ])
  } catch {
    const reason = timedOut ? 'timed out' : 'could not be read'
    throw new Error(`${label} response body ${reason} after ${requestTimeoutMs} ms (HTTP ${response.status()}).`)
  } finally {
    clearTimeout(timeout)
  }
}
async function checkpoint(message) {
  const line = `[${new Date().toISOString()}] ${message}\n`
  console.log(`[payments] ${message}`)
  await appendFile(progressPath, line, 'utf8')
}
const checkoutDb = new Pool({
  host: 'checkout-db', database: 'checkout', user: 'checkout', password: process.env.CHECKOUT_TEST_DB_PASSWORD,
  connectionTimeoutMillis: 5000, query_timeout: 10000, statement_timeout: 10000, lock_timeout: 5000,
})
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })

async function newTestPage(options = {}) {
  const page = await browser.newPage({ baseURL, ...options })
  page.setDefaultTimeout(requestTimeoutMs)
  page.setDefaultNavigationTimeout(requestTimeoutMs)
  return page
}

async function newEnglishPage() {
  const page = await newTestPage({ viewport: { width: 390, height: 844 } })
  await page.goto('/sign-in')
  await page.getByRole('button', { name: 'English', exact: true }).click()
  return page
}

async function followMailpitLink(page, email, path) {
  for (let attempt = 0; attempt < 20; attempt++) {
    const response = await testFetch('http://mailpit:8025/api/v1/message/latest')
    if (response.ok) {
      const { To, Text } = await response.json()
      const link = Text?.match(/https?:\/\/[^\s<>]+/)?.[0]
      if (To?.some(recipient => recipient.Address === email) && link) {
        const url = new URL(link)
        if (url.pathname === path) {
          await page.goto(url.pathname + url.search)
          return
        }
      }
    }
    await new Promise(resolve => setTimeout(resolve, 500))
  }
  assert.fail('No test email delivered for ' + path)
}

async function createCustomer() {
  const page = await newEnglishPage()
  const email = `payments-${runId}@example.test`
  await page.getByRole('link', { name: 'Create a customer account', exact: true }).click()
  await page.getByLabel('Display name').fill('Payments Fixture')
  await page.getByLabel('Email', { exact: true }).fill(email)
  await page.getByLabel('New password').fill(password)
  await page.getByRole('button', { name: 'Create account', exact: true }).click()
  await page.getByText('Check your email to verify your account.').waitFor()
  await followMailpitLink(page, email, '/verify-email')
  await page.getByRole('button', { name: 'Verify email', exact: true }).click()
  await page.getByText('Email verified. You can now sign in.').waitFor()
  await signInPage(page, email, password)
  const session = await (await timedRequest(page).get('/api/v1/auth/session', { headers })).json()
  assert.equal(session.role, 'Customer')
  return page
}

async function startLocalPaymentFromOrderPage(page, orderId) {
  const path = `/api/v1/orders/${orderId}/payment-attempts`
  const requestPromise = page.waitForRequest(request =>
    new URL(request.url()).pathname === path && request.method() === 'POST', { timeout: 15000 })
  const responsePromise = page.waitForResponse(response =>
    new URL(response.url()).pathname === path && response.request().method() === 'POST', { timeout: 15000 })
  await page.getByRole('button', { name: 'Start test payment', exact: true }).click()
  const [request, response] = await Promise.all([requestPromise, responsePromise])
  assert.equal(response.status(), 200, 'the order page starts a local payment attempt')
  return {
    idempotencyKey: request.headers()['idempotency-key'],
    attempt: await responseJsonWithTimeout(response, 'Payment attempt start'),
  }
}

async function simulateLocalPaymentFromOrderPage(page, orderId, attemptId, outcome) {
  const action = outcome === 'capture' ? 'simulate' : 'simulate-failure'
  const path = `/api/v1/orders/${orderId}/payment-attempts/${attemptId}/${action}`
  const responsePromise = page.waitForResponse(response =>
    new URL(response.url()).pathname === path && response.request().method() === 'POST', { timeout: requestTimeoutMs })
    .then(response => ({ response }), () => ({ response: null }))
  const buttonName = outcome === 'capture' ? 'Simulate successful payment' : 'Simulate a declined payment'
  if (outcome === 'failure') await checkpoint('decline button click started')
  await page.getByRole('button', { name: buttonName, exact: true }).click({ timeout: requestTimeoutMs })
  if (outcome === 'failure') await checkpoint('decline button click returned')
  const responseResult = await responsePromise
  const response = responseResult.response
  if (!response) {
    if (outcome === 'failure') await checkpoint(`decline response headers timed out after ${requestTimeoutMs} ms`)
    throw new Error(`Local ${outcome} simulation response headers timed out after ${requestTimeoutMs} ms.`)
  }
  if (outcome === 'failure')
    await checkpoint(`decline response headers received (HTTP ${response.status()})`)
  assert.equal(response.status(), 200, `the order page submits a local ${outcome} simulation`)
  // Keep the UI check at the HTTP boundary. The later replay and persisted-state
  // assertions validate the deterministic local event without reading this body.
  return {
    httpStatus: response.status(),
    eventId: `local-sim-${attemptId.replaceAll('-', '')}-${action === 'simulate' ? 'capture' : 'failure'}`,
  }
}

async function formatTryAmount(page, amountMinor) {
  return page.evaluate(amount => new Intl.NumberFormat('tr-TR', {
    style: 'currency', currency: 'TRY',
  }).format(amount / 100), amountMinor)
}

async function createDeliveryAddress(page) {
  const response = await timedRequest(page).post('/api/v1/customer/addresses', { headers, data: {
    recipient: 'Payments Fixture', phone: '+905551112233', countryCode: 'TR',
    city: 'İstanbul', district: 'Kadıköy', neighborhood: 'Moda', postalCode: '34710',
    addressLine1: 'Test Sokak 12', addressLine2: 'Daire 3', deliveryInstructions: 'Sentetik test adresi',
  } })
  assert.equal(response.status(), 201)
  return response.json()
}

async function readProduct(page) {
  const response = await timedRequest(page).get('/api/catalog/products/' + slug + '?lang=en', { headers })
  assert.equal(response.status(), 200)
  return response.json()
}

async function readInventory(offerIds) {
  const response = await testFetch('http://inventory:8080/internal/v1/offers/lookup', {
    method: 'POST',
    headers: {
      'content-type': 'application/json',
      'X-Service-Key': process.env.INVENTORY_KEY || 'local-inventory-key',
      'X-Moda-Request': '1',
    },
    body: JSON.stringify({ offerIds }),
  })
  assert.equal(response.status, 200, 'Inventory internal test lookup succeeds')
  return (await response.json()).offers
}

async function createCampaign(seller, offerId, channel) {
  const response = await timedRequest(seller).post('/api/v1/seller/share-links', {
    headers, data: { offerId, channel },
  })
  assert.equal(response.status(), 201)
  const link = await response.json()
  const code = new URL(link.shareUrl, baseURL).hash.slice('#campaign='.length)
  assert.match(code, /^[A-Za-z0-9_-]{43}$/)
  assert.equal(link.code, code, 'the raw code is shown only in the create response')
  return { id: link.id, code, channel }
}

async function readCampaignReport(seller) {
  const response = await timedRequest(seller).get('/api/v1/seller/share-links', { headers })
  assert.equal(response.status(), 200)
  return response.json()
}

function signEvent(event) {
  const canonical = [event.eventId, event.attemptId, String(event.amountMinor), event.currency, event.outcome].join('\n')
  return 'sha256=' + createHmac('sha256', webhookSecret).update(canonical, 'utf8').digest('hex')
}

async function postEvent(event) {
  const response = await testFetch('http://payments:8080/internal/v1/events', {
    method: 'POST',
    headers: {
      'content-type': 'application/json',
      'X-Service-Key': paymentsKey,
      'X-Moda-Request': '1',
      'X-Moda-Payment-Signature': signEvent(event),
    },
    body: JSON.stringify(event),
  })
  return { response, body: await response.json() }
}

async function createInternalAttempt(orderId, customerId, idempotencyKey, sellerOrderId, amountMinor = 100) {
  const response = await testFetch('http://payments:8080/internal/v1/attempts', {
    method: 'POST',
    headers: {
      'content-type': 'application/json',
      'X-Service-Key': paymentsKey,
      'X-Moda-Request': '1',
      'Idempotency-Key': idempotencyKey,
    },
    body: JSON.stringify({
      orderId, customerId, idempotencyKey, amountMinor, currency: 'TRY',
      expiresAt: new Date(Date.now() + 600000).toISOString(),
      sellerSplits: [{ sellerOrderId, sellerId: 'synthetic-seller', amountMinor }],
    }),
  })
  return { response, body: await response.json() }
}

async function createAttemptBeforeCheckout(order, customerId, idempotencyKey) {
  const response = await testFetch('http://payments:8080/internal/v1/attempts', {
    method: 'POST',
    headers: {
      'content-type': 'application/json',
      'X-Service-Key': paymentsKey,
      'X-Moda-Request': '1',
      'Idempotency-Key': idempotencyKey,
    },
    body: JSON.stringify({
      orderId: order.orderId,
      customerId,
      idempotencyKey,
      amountMinor: order.payableTotalMinor,
      currency: order.currency,
      expiresAt: order.reservationExpiresAt,
      sellerSplits: order.sellerOrders.map(seller => ({
        sellerOrderId: seller.sellerOrderId,
        sellerId: seller.sellerId,
        amountMinor: seller.merchandiseSubtotalMinor,
      })),
      nonSellerAmountMinor: order.deliverySubtotalMinor,
    }),
  })
  return { response, body: await response.json() }
}

async function waitForOrder(page, orderId, statuses) {
  const deadline = Date.now() + 15000
  let order
  while (Date.now() < deadline) {
    const response = await timedRequest(page).get('/api/v1/orders/' + orderId, { headers })
    assert.equal(response.status(), 200)
    order = await response.json()
    if (statuses.includes(order.status)) return order
    await new Promise(resolve => setTimeout(resolve, 200))
  }
  assert.fail(`Order did not reach ${statuses.join(' or ')}; status was ${order?.status}`)
}

try {
  await writeFile(progressPath, '', 'utf8')
  const customer = await createCustomer()
  await checkpoint('customer account verified and signed in')
  const deliveryAddress = await createDeliveryAddress(customer)
  const product = await readProduct(customer)
  const variant = product.variants.find(item => item.label === 'M')
  assert.ok(variant, 'the fixture must include an M variant')
  const deniz = variant.offers.find(offer => offer.sellerId === 'deniz')
  const kiyi = variant.offers.find(offer => offer.sellerId === 'kiyi')
  assert.ok(deniz && kiyi, 'the fixture must include offers from both sellers')

  const seller = await newTestPage({ viewport: { width: 390, height: 844 } })
  await signInPage(seller, 'deniz', process.env.MODA_DENIZ_PASSWORD || 'deniz-local')
  const firstCampaign = await createCampaign(seller, deniz.id, 'instagram')
  const laterCampaign = await createCampaign(seller, deniz.id, 'tiktok')
  assert.notEqual(firstCampaign.code, laterCampaign.code)
  const visit = await timedRequest(customer).post('/api/v1/share-links/views', {
    headers, data: { code: firstCampaign.code, slug, variantId: variant.id },
  })
  assert.equal((await visit.json()).counted, true)

  // A prior checkout test may have left a short reservation; wait until both offers are sellable again.
  let startingInventory
  const availabilityDeadline = Date.now() + 20000
  while (Date.now() < availabilityDeadline) {
    startingInventory = await readInventory([deniz.id, kiyi.id])
    if (startingInventory.length === 2 && startingInventory.every(offer => offer.available > 0)) break
    await new Promise(resolve => setTimeout(resolve, 250))
  }
  assert.equal(startingInventory.length, 2)
  assert.ok(startingInventory.every(offer => offer.available > 0), 'both fixture offers need one sellable unit')
  await checkpoint('campaigns created and both offers are available')

  for (const offer of [deniz, kiyi]) {
    const added = await timedRequest(customer).put('/api/v1/cart/items/' + offer.id, {
      headers,
      data: { quantity: 1, campaignCode: offer.id === deniz.id ? firstCampaign.code : laterCampaign.code },
    })
    assert.equal(added.status(), 200)
  }
  const cart = await (await timedRequest(customer).get('/api/v1/cart?lang=en', { headers })).json()
  assert.equal(Object.hasOwn(cart, 'campaignId'), false, 'cart responses do not expose internal campaign IDs')
  const cartAttribution = await checkoutDb.query('SELECT campaign_id,campaign_capture_closed FROM carts WHERE id=$1', [cart.id])
  assert.equal(cartAttribution.rows[0]?.campaign_id, firstCampaign.id, 'the first valid code wins even when a later seller offer carries another code')
  assert.equal(cartAttribution.rows[0]?.campaign_capture_closed, true)
  const quoteKey = `payment-quote-${runId}`
  const createQuote = (cartVersion = cart.version) => timedRequest(customer).post('/api/v1/checkout/quote', {
    headers: { ...headers, 'Idempotency-Key': quoteKey },
    data: { cartVersion, addressId: deliveryAddress.id },
  })
  const quoteResponse = await createQuote()
  assert.equal(quoteResponse.status(), 200)
  const quote = await quoteResponse.json()
  const quoteReplay = await createQuote()
  assert.equal(quoteReplay.status(), 200)
  assert.equal((await quoteReplay.json()).quoteId, quote.quoteId, 'same-key quote replay returns the same immutable quote')
  const changedQuoteReplay = await createQuote(cart.version + 1)
  assert.equal(changedQuoteReplay.status(), 409, 'a quote idempotency key cannot replay a changed cart version')
  assert.equal((await changedQuoteReplay.json()).code, 'idempotency_key_reused')
  assert.equal(Object.hasOwn(quote, 'campaignId'), false, 'quote responses do not expose internal campaign IDs')
  const quoteAttribution = await checkoutDb.query('SELECT campaign_id FROM checkout_quotes WHERE id=$1', [quote.quoteId])
  assert.equal(quoteAttribution.rows[0]?.campaign_id, firstCampaign.id, 'the immutable quote retains the first campaign')
  assert.equal(quote.sellerGroups.length, 2)
  assert.equal(quote.merchandiseSubtotalMinor,
    quote.sellerGroups.reduce((sum, seller) => sum + seller.merchandiseSubtotalMinor, 0))

  const orderKey = `payment-order-${runId}`
  const acceptedResponse = await timedRequest(customer).post('/api/v1/orders', {
    headers: { ...headers, 'Idempotency-Key': orderKey },
    data: { quoteId: quote.quoteId },
  })
  assert.equal(acceptedResponse.status(), 202)
  const accepted = await acceptedResponse.json()
  const order = await waitForOrder(customer, accepted.orderId, ['awaiting_payment', 'expired'])
  assert.equal(order.status, 'awaiting_payment')
  assert.equal(Object.hasOwn(order, 'campaignId'), false, 'customer order responses do not expose internal campaign IDs')
  const orderAttribution = await checkoutDb.query('SELECT campaign_id FROM checkout_orders WHERE id=$1', [order.orderId])
  assert.equal(orderAttribution.rows[0]?.campaign_id, firstCampaign.id, 'the order retains the campaign through reservation')
  assert.deepEqual(order.sellerOrders.map(seller => seller.sellerId).sort(), ['deniz', 'kiyi'])
  await checkpoint('two-seller quote and order reservation completed')

  const preCaptureReport = await readCampaignReport(seller)
  const preCaptureCampaign = preCaptureReport.items.find(item => item.id === firstCampaign.id)
  assert.equal(preCaptureCampaign?.confirmedOrders, 0,
    'a quoted or awaiting-payment order is not yet a conversion')
  assert.equal(preCaptureCampaign?.successfulCartAdds, 1, 'the first valid campaign basket add is counted once')
  assert.equal(preCaptureCampaign?.quotesCreated, 1, 'quote replay does not inflate campaign quote counts')
  assert.equal(preCaptureCampaign?.paymentAttemptsStarted, 0)
  assert.equal(preCaptureReport.items.find(item => item.id === laterCampaign.id)?.confirmedOrders, 0)

  const orderLines = order.sellerOrders.flatMap(seller => seller.lines)
  const reservedInventory = await readInventory([deniz.id, kiyi.id])
  for (const before of startingInventory) {
    const reserved = reservedInventory.find(item => item.id === before.id)
    const quantity = orderLines.filter(line => line.offerId === before.id).reduce((sum, line) => sum + line.quantity, 0)
    assert.equal(reserved.onHand, before.onHand, 'reservation does not consume on-hand stock before capture')
    assert.equal(reserved.reserved, before.reserved + quantity, 'reservation only increments reserved stock')
  }

  await customer.goto(`/orders/${order.orderId}`, { waitUntil: 'domcontentloaded' })
  await checkpoint('customer order page loaded')
  await customer.getByRole('heading', { name: 'Stock reserved', exact: true }).waitFor()
  await checkpoint('reserved order heading visible')
  const localPaymentPanel = customer.locator('.local-payment')
  await localPaymentPanel.getByText('This is a local test flow. No real money is charged.', { exact: true }).waitFor()
  await checkpoint('local simulator panel visible')

  const firstUiAttempt = await startLocalPaymentFromOrderPage(customer, order.orderId)
  await checkpoint('first local payment attempt started')
  const attemptKey = firstUiAttempt.idempotencyKey
  assert.ok(attemptKey, 'the order page sends an Idempotency-Key for its first payment attempt')
  const firstAttempt = firstUiAttempt.attempt
  assert.equal(firstAttempt.orderId, order.orderId)
  assert.equal(firstAttempt.provider, 'local_simulator', 'the browser journey uses only the local payment simulator')
  assert.equal(firstAttempt.status, 'pending')
  assert.equal(firstAttempt.amountMinor, order.payableTotalMinor)
  assert.equal(firstAttempt.nonSellerAmountMinor, order.deliverySubtotalMinor)
  assert.equal(firstAttempt.sellerSplits.length, 2)
  assert.equal(firstAttempt.sellerSplits.reduce((sum, split) => sum + split.grossAmountMinor, 0), order.merchandiseSubtotalMinor)
  assert.ok(firstAttempt.sellerSplits.every(split => split.commissionAmountMinor === 0 && split.sellerAmountMinor === split.grossAmountMinor))
  const visiblePaymentDue = await localPaymentPanel.locator('.local-payment-actions p strong').textContent()
  const visibleOrderTotal = await customer.locator('.checkout-grand-total strong').textContent()
  assert.equal(visiblePaymentDue?.trim(), await formatTryAmount(customer, firstAttempt.amountMinor),
    'the order page shows the exact TRY amount due for the local payment')
  assert.equal(visiblePaymentDue?.trim(), visibleOrderTotal?.trim(),
    'the local payment amount matches the customer-visible payable total')

  const createAttempt = () => timedRequest(customer).post(`/api/v1/orders/${order.orderId}/payment-attempts`, {
    headers: { ...headers, 'Idempotency-Key': attemptKey },
  })
  await checkpoint('checking idempotent payment attempt replay')
  const replayResponse = await createAttempt()
  await checkpoint('idempotent payment attempt replay returned')
  assert.equal(replayResponse.status(), 200)
  assert.equal((await replayResponse.json()).attemptId, firstAttempt.attemptId, 'same-key payment attempt replay returns one attempt')

  await checkpoint('simulating a declined payment attempt')
  const failedSimulation = await simulateLocalPaymentFromOrderPage(
    customer, order.orderId, firstAttempt.attemptId, 'failure')
  await checkpoint('declined payment simulation returned')
  assert.equal(failedSimulation.httpStatus, 200, 'the browser received the accepted local failure response')
  await localPaymentPanel.getByRole('status').filter({
    hasText: 'Simulated payment failed. You can retry the attempt.',
  }).waitFor()
  await checkpoint('decline confirmation is visible')
  const failedReplay = await timedRequest(customer).post(
    `/api/v1/orders/${order.orderId}/payment-attempts/${firstAttempt.attemptId}/simulate-failure`, { headers })
  await checkpoint('declined payment replay returned')
  assert.equal(failedReplay.status(), 200)
  assert.equal((await failedReplay.json()).eventId, failedSimulation.eventId, 'retrying a lost failure response replays the same local event')
  const stillPayable = await waitForOrder(customer, order.orderId, ['awaiting_payment', 'confirmed'])
  assert.equal(stillPayable.status, 'awaiting_payment')
  const failedAttemptResponse = await testFetch(`http://payments:8080/internal/v1/attempts/${firstAttempt.attemptId}`, {
    headers: { 'X-Service-Key': paymentsKey },
  })
  assert.equal(failedAttemptResponse.status, 200)
  assert.equal((await failedAttemptResponse.json()).status, 'failed')
  await checkpoint('declined attempt was recorded')

  await customer.getByRole('button', { name: 'Try another test attempt', exact: true }).click()
  const retryStartButton = customer.getByRole('button', { name: 'Start test payment', exact: true })
  await retryStartButton.waitFor({ state: 'visible' })
  const retryUiAttempt = await startLocalPaymentFromOrderPage(customer, order.orderId)
  const retryKey = retryUiAttempt.idempotencyKey
  const attempt = retryUiAttempt.attempt
  assert.ok(retryKey && retryKey !== attemptKey,
    'the order page uses a new idempotency key after a declined attempt')
  assert.notEqual(attempt.attemptId, firstAttempt.attemptId, 'a failed attempt can be retried with a new idempotency key while stock is held')
  assert.equal(attempt.provider, 'local_simulator', 'the retry also stays on the local simulator')
  assert.equal(attempt.status, 'pending')
  assert.equal(attempt.amountMinor, order.payableTotalMinor)
  const retryPaymentDue = await localPaymentPanel.locator('.local-payment-actions p strong').textContent()
  assert.equal(retryPaymentDue?.trim(), await formatTryAmount(customer, attempt.amountMinor),
    'the retry shows the same payable amount before capture')
  for (const width of [390, 1280]) {
    await customer.setViewportSize({ width, height: 900 })
    assert.equal(await localPaymentPanel.isVisible(), true,
      `the pending payment panel is visible at ${width}px`)
    const captureButton = localPaymentPanel.getByRole('button', { name: 'Simulate successful payment', exact: true })
    assert.equal(await captureButton.isVisible(), true,
      `the capture action is visible at ${width}px`)
    const dueAtWidth = await localPaymentPanel.locator('.local-payment-actions p strong').textContent()
    const payableAtWidth = await customer.locator('.checkout-grand-total strong').textContent()
    assert.equal(dueAtWidth?.trim(), await formatTryAmount(customer, attempt.amountMinor),
      `the displayed payment amount is correct at ${width}px`)
    assert.equal(dueAtWidth?.trim(), payableAtWidth?.trim(),
      `the displayed payment amount matches the payable total at ${width}px`)
    assert.equal(await captureButton.evaluate(button => {
      const rect = button.getBoundingClientRect()
      return rect.width > 0 && rect.left >= -1 && rect.right <= window.innerWidth + 1
    }), true, `the capture action fits within the ${width}px viewport`)
    assert.equal(await customer.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), true,
      `the order page has no horizontal overflow at ${width}px`)
  }
  const failedCampaign = (await readCampaignReport(seller)).items.find(item => item.id === firstCampaign.id)
  assert.equal(failedCampaign?.paymentAttemptsStarted, 2, 'a replayed attempt does not inflate starts; a new attempt is counted')
  assert.equal(failedCampaign?.paymentAttemptsFailed, 1, 'a replayed failure outcome is counted once')
  assert.equal(failedCampaign?.paymentAttemptsCaptured, 0, 'a pending payment attempt is not counted as captured')

  const badEvent = {
    eventId: `wrong-amount-${randomUUID()}`,
    attemptId: attempt.attemptId,
    amountMinor: attempt.amountMinor + 1,
    currency: attempt.currency,
    outcome: 'captured',
  }
  const badResult = await postEvent(badEvent)
  assert.equal(badResult.response.status, 422)
  assert.equal(badResult.body.code, 'amount_or_currency_mismatch')
  const stillReserved = await waitForOrder(customer, order.orderId, ['awaiting_payment', 'confirmed'])
  assert.equal(stillReserved.status, 'awaiting_payment', 'a wrong amount cannot confirm the order')
  const beforeCapture = await readInventory([deniz.id, kiyi.id])
  for (const before of startingInventory) {
    const current = beforeCapture.find(item => item.id === before.id)
    assert.equal(current.onHand, before.onHand, 'invalid and pending payment events do not consume stock')
  }

  const anonymous = await newTestPage()
  const unauthorizedCapture = await timedRequest(anonymous).post(
    `/api/v1/orders/${order.orderId}/payment-attempts/${attempt.attemptId}/simulate`, { headers })
  assert.ok([401, 403].includes(unauthorizedCapture.status()), 'the simulator cannot be invoked without the owning customer session')
  await anonymous.close()

  const admin = await newTestPage({ viewport: { width: 390, height: 844 } })
  let sellerSuspended = false
  let paymentTestError
  try {
    await signInPage(admin, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local')
    const suspension = await timedRequest(admin).post('/api/v1/admin/sellers/kiyi/suspension', {
      headers, data: { reason: 'Pause a boutique during the synthetic checkout test' },
    })
    sellerSuspended = suspension.status() === 204
    assert.equal(suspension.status(), 204, 'the fixture boutique can be suspended during a held order')

    const blockedAttemptResponse = await timedRequest(customer).post(`/api/v1/orders/${order.orderId}/payment-attempts`, {
      headers: { ...headers, 'Idempotency-Key': retryKey },
    })
    assert.equal(blockedAttemptResponse.status(), 409)
    assert.equal((await blockedAttemptResponse.json()).code, 'seller_unavailable',
      'a suspended boutique cannot start or replay a payment attempt')

    const blockedCapture = await timedRequest(customer).post(
      `/api/v1/orders/${order.orderId}/payment-attempts/${attempt.attemptId}/simulate`, { headers })
    assert.equal(blockedCapture.status(), 409)
    assert.equal((await blockedCapture.json()).code, 'seller_unavailable',
      'the simulator cannot capture an order after one boutique is suspended')
    assert.equal((await waitForOrder(customer, order.orderId, ['awaiting_payment'])).status, 'awaiting_payment')
    const heldInventory = await readInventory([deniz.id, kiyi.id])
    for (const before of startingInventory) {
      const current = heldInventory.find(item => item.id === before.id)
      assert.equal(current.onHand, before.onHand, 'a suspended-seller order does not consume stock')
    }

    const suspendedAttempt = await testFetch(`http://payments:8080/internal/v1/attempts/${attempt.attemptId}`, {
      headers: { 'X-Service-Key': paymentsKey },
    })
    assert.equal(suspendedAttempt.status, 200)
    assert.equal((await suspendedAttempt.json()).status, 'pending',
      'the simulator does not record a capture while the boutique is suspended')
  } catch (error) {
    paymentTestError = error
    throw error
  } finally {
    try {
      if (sellerSuspended) {
        try {
          const reactivation = await timedRequest(admin).post('/api/v1/admin/sellers/kiyi/reactivation', {
            headers, data: { reason: 'Resume the synthetic checkout fixture after test cleanup' },
          })
          if (reactivation.status() !== 204)
            throw new Error(`Could not reactivate the Kiyi payment fixture: ${reactivation.status()}`)
        } catch (cleanupError) {
          if (paymentTestError) console.error(cleanupError.message)
          else throw cleanupError
        }
      }
    } finally {
      await admin.close()
    }
  }

  const simulated = await simulateLocalPaymentFromOrderPage(
    customer, order.orderId, attempt.attemptId, 'capture')
  assert.equal(simulated.httpStatus, 200, 'the browser received the accepted local capture response')
  await customer.getByRole('heading', { name: 'Order confirmed', exact: true }).waitFor({ timeout: 15000 })
  const uiConfirmedOrderResponse = await timedRequest(customer).get(`/api/v1/orders/${order.orderId}`, { headers })
  assert.equal(uiConfirmedOrderResponse.status(), 200)
  const uiConfirmedOrder = await uiConfirmedOrderResponse.json()
  await checkpoint('retry captured and customer order confirmed')
  assert.equal(uiConfirmedOrder.status, 'confirmed', 'the visible order page confirms after local UI capture')
  assert.equal(uiConfirmedOrder.payableTotalMinor, attempt.amountMinor,
    'the confirmed order total matches the payment amount shown before capture')
  const capturedAttemptResponse = await testFetch(`http://payments:8080/internal/v1/attempts/${attempt.attemptId}`, {
    headers: { 'X-Service-Key': paymentsKey },
  })
  assert.equal(capturedAttemptResponse.status, 200)
  assert.equal((await capturedAttemptResponse.json()).status, 'captured',
    'Payments records the order-page UI capture as captured')
  const simulateReplay = await timedRequest(customer).post(
    `/api/v1/orders/${order.orderId}/payment-attempts/${attempt.attemptId}/simulate`, { headers })
  assert.equal(simulateReplay.status(), 200)
  const replayedCapture = await simulateReplay.json()
  assert.equal(replayedCapture.status, 'processed', 'a captured order still replays the original simulator event')
  assert.equal(replayedCapture.eventId, simulated.eventId, 'retrying a lost capture response replays the same local event')
  const confirmed = await waitForOrder(customer, order.orderId, ['confirmed'])
  assert.ok(confirmed.sellerOrders.every(seller => seller.status === 'confirmed'))

  const successfulEvent = {
    eventId: simulated.eventId,
    attemptId: attempt.attemptId,
    amountMinor: attempt.amountMinor,
    currency: attempt.currency,
    outcome: 'captured',
  }
  for (let replay = 0; replay < 2; replay++) {
    const result = await postEvent(successfulEvent)
    assert.equal(result.response.status, 200)
    assert.equal(result.body.status, 'processed', 'repeated callback returns the already processed payment event')
  }

  const wrongReportKey = await testFetch('http://checkout:8080/internal/v1/campaign-conversions', {
    method: 'POST', headers: { 'content-type': 'application/json', 'X-Service-Key': process.env.CHECKOUT_KEY || 'local-checkout-key', 'X-Moda-Request': '1' },
    body: JSON.stringify({ campaignIds: [firstCampaign.id] }),
  })
  assert.equal(wrongReportKey.status, 401, 'campaign reporting has a key separate from the general Checkout service key')
  const internalReport = await testFetch('http://checkout:8080/internal/v1/campaign-conversions', {
    method: 'POST', headers: {
      'content-type': 'application/json',
      'X-Moda-Checkout-Promotions-Key': process.env.CHECKOUT_PROMOTIONS_KEY || 'local-checkout-promotions-read-key-please-rotate-0001',
      'X-Moda-Request': '1',
    },
    body: JSON.stringify({ campaignIds: [firstCampaign.id, laterCampaign.id] }),
  })
  assert.equal(internalReport.status, 200)
  const paidCounts = (await internalReport.json()).items
  assert.equal(paidCounts.find(item => item.campaignId === firstCampaign.id)?.confirmedOrders, 1,
    'campaign conversion becomes visible only after capture and confirmed paid state')
  assert.equal(paidCounts.find(item => item.campaignId === laterCampaign.id)?.confirmedOrders, 0,
    'the later touch receives a zero conversion aggregate')
  const finalCampaignReport = await readCampaignReport(seller)
  const convertedCampaign = finalCampaignReport.items.find(item => item.id === firstCampaign.id)
  assert.equal(convertedCampaign.confirmedOrders, 1, 'seller report counts one captured and confirmed order')
  assert.equal(convertedCampaign.successfulCartAdds, 1)
  assert.equal(convertedCampaign.quotesCreated, 1)
  assert.equal(convertedCampaign.paymentAttemptsStarted, 2)
  assert.equal(convertedCampaign.paymentAttemptsFailed, 1)
  assert.equal(convertedCampaign.paymentAttemptsCaptured, 1, 'capture and callback replay produce one captured attempt count')
  assert.equal(convertedCampaign.productPageLoads, 1)
  assert.equal(convertedCampaign.purchasedBoutiques.find(item => item.sellerId === 'deniz')?.confirmedOrders, 1,
    'the campaign report identifies the source boutique separately from purchased-boutique seller-order counts')
  assert.equal(convertedCampaign.purchasedBoutiques.find(item => item.sellerId === 'kiyi')?.confirmedOrders, 1,
    'purchased boutiques appear only as aggregate seller-order counts')
  assert.equal(JSON.stringify(finalCampaignReport).includes(order.orderId), false, 'seller reports never reveal customer order identifiers')
  assert.equal(/customerId|orderId|@example\.test/i.test(JSON.stringify(finalCampaignReport)), false,
    'Checkout funnel reports do not include customer or order identity fields')
  assert.equal(finalCampaignReport.items.find(item => item.id === laterCampaign.id)?.confirmedOrders, 0)

  const capturedInventory = await readInventory([deniz.id, kiyi.id])
  for (const before of startingInventory) {
    const after = capturedInventory.find(item => item.id === before.id)
    const quantity = orderLines.filter(line => line.offerId === before.id).reduce((sum, line) => sum + line.quantity, 0)
    assert.equal(after.onHand, before.onHand - quantity, 'successful simulator capture consumes each reserved line once')
    assert.equal(after.reserved, before.reserved, 'capture releases the reservation counter as stock is consumed')
  }

  const raceCampaign = await createCampaign(seller, deniz.id, 'instagram')
  const raceAdd = await timedRequest(customer).put('/api/v1/cart/items/' + deniz.id, {
    headers, data: { quantity: 1, campaignCode: raceCampaign.code },
  })
  assert.equal(raceAdd.status(), 200)
  const raceCart = await (await timedRequest(customer).get('/api/v1/cart?lang=en', { headers })).json()
  const raceQuoteKey = `receipt-race-quote-${runId}`
  const raceQuoteResponse = await timedRequest(customer).post('/api/v1/checkout/quote', {
    headers: { ...headers, 'Idempotency-Key': raceQuoteKey },
    data: { cartVersion: raceCart.version, addressId: deliveryAddress.id },
  })
  assert.equal(raceQuoteResponse.status(), 200)
  const raceQuote = await raceQuoteResponse.json()
  const raceOrderResponse = await timedRequest(customer).post('/api/v1/orders', {
    headers: { ...headers, 'Idempotency-Key': `receipt-race-order-${runId}` },
    data: { quoteId: raceQuote.quoteId },
  })
  assert.equal(raceOrderResponse.status(), 202)
  const raceAccepted = await raceOrderResponse.json()
  const raceOrder = await waitForOrder(customer, raceAccepted.orderId, ['awaiting_payment', 'expired'])
  assert.equal(raceOrder.status, 'awaiting_payment')
  const raceOrderStored = await checkoutDb.query(
    'SELECT customer_id,campaign_id FROM checkout_orders WHERE id=$1', [raceOrder.orderId])
  assert.equal(raceOrderStored.rows[0]?.campaign_id, raceCampaign.id,
    'the callback-race order carries its campaign attribution')
  const raceAttemptKey = `receipt-race-attempt-${runId}`
  const raceAttemptBeforeCheckout = await createAttemptBeforeCheckout(
    raceOrder, raceOrderStored.rows[0].customer_id, raceAttemptKey)
  assert.equal(raceAttemptBeforeCheckout.response.status, 201,
    'Payments can persist an attempt before Checkout records its aggregate start receipt')
  const raceAttempt = raceAttemptBeforeCheckout.body
  const beforeRaceOutcome = (await readCampaignReport(seller)).items.find(item => item.id === raceCampaign.id)
  assert.equal(beforeRaceOutcome?.paymentAttemptsStarted, 0)
  assert.equal(beforeRaceOutcome?.paymentAttemptsFailed, 0)

  const failureBeforeStartReceipt = await timedRequest(customer).post(
    `/api/v1/orders/${raceOrder.orderId}/payment-attempts/${raceAttempt.attemptId}/simulate-failure`, { headers })
  assert.equal(failureBeforeStartReceipt.status(), 200,
    'a terminal failed outcome can arrive before the attempt-start receipt is written')
  const afterRaceOutcome = (await readCampaignReport(seller)).items.find(item => item.id === raceCampaign.id)
  assert.equal(afterRaceOutcome?.paymentAttemptsStarted, 1,
    'an outcome-first receipt also counts exactly one started attempt')
  assert.equal(afterRaceOutcome?.paymentAttemptsFailed, 1,
    'the outcome-first failure increments its terminal aggregate once')

  const checkoutStartReplay = await timedRequest(customer).post(
    `/api/v1/orders/${raceOrder.orderId}/payment-attempts`, {
      headers: { ...headers, 'Idempotency-Key': raceAttemptKey },
    })
  assert.equal(checkoutStartReplay.status(), 200)
  const replayedRaceAttempt = await checkoutStartReplay.json()
  assert.equal(replayedRaceAttempt.attemptId, raceAttempt.attemptId)
  assert.equal(replayedRaceAttempt.status, 'failed', 'Checkout can replay the already failed payment attempt')
  const duplicateCheckoutStartReplay = await timedRequest(customer).post(
    `/api/v1/orders/${raceOrder.orderId}/payment-attempts`, {
      headers: { ...headers, 'Idempotency-Key': raceAttemptKey },
    })
  assert.equal(duplicateCheckoutStartReplay.status(), 200)
  assert.equal((await duplicateCheckoutStartReplay.json()).attemptId, raceAttempt.attemptId)
  const afterRaceStartReplay = (await readCampaignReport(seller)).items.find(item => item.id === raceCampaign.id)
  assert.equal(afterRaceStartReplay?.paymentAttemptsStarted, 1,
    'later Checkout start and idempotent replays do not recount the outcome-first attempt')
  assert.equal(afterRaceStartReplay?.paymentAttemptsFailed, 1)

  const raceRetry = await timedRequest(customer).post(`/api/v1/orders/${raceOrder.orderId}/payment-attempts`, {
    headers: { ...headers, 'Idempotency-Key': `receipt-race-retry-${runId}` },
  })
  assert.equal(raceRetry.status(), 200)
  const raceRetryAttempt = await raceRetry.json()
  assert.equal(raceRetryAttempt.status, 'pending')
  const raceCapture = await timedRequest(customer).post(
    `/api/v1/orders/${raceOrder.orderId}/payment-attempts/${raceRetryAttempt.attemptId}/simulate`, { headers })
  assert.equal(raceCapture.status(), 200)
  assert.equal((await waitForOrder(customer, raceOrder.orderId, ['confirmed'])).status, 'confirmed')
  const finalRaceMetrics = (await readCampaignReport(seller)).items.find(item => item.id === raceCampaign.id)
  assert.equal(finalRaceMetrics?.paymentAttemptsStarted, 2,
    'a separate retry counts once after the outcome-first attempt')
  assert.equal(finalRaceMetrics?.paymentAttemptsFailed, 1)
  assert.equal(finalRaceMetrics?.paymentAttemptsCaptured, 1)
  assert.equal(finalRaceMetrics?.confirmedOrders, 1,
    'the retried callback confirms one campaign order after the failed attempt')
  await checkpoint('outcome-first callback and retry race completed')

  const idempotencyCustomer = `idempotency-${runId}`
  const idempotencyKey = `same-customer-key-${runId}`
  const idempotencyOrder = randomUUID()
  const idempotencyAttempt = await createInternalAttempt(idempotencyOrder, idempotencyCustomer,
    idempotencyKey, randomUUID())
  assert.equal(idempotencyAttempt.response.status, 201)
  const crossOrderKey = await createInternalAttempt(randomUUID(), idempotencyCustomer,
    idempotencyKey, randomUUID(), 200)
  assert.equal(crossOrderKey.response.status, 409)
  assert.equal(crossOrderKey.body.code, 'idempotency_key_reused', 'a customer cannot reuse a payment key on another order')

  const recoveryCustomer = `recovery-${runId}`
  const recoveryOrder = randomUUID()
  const failedKey = `late-capture-failed-${runId}`
  const failedAttemptResult = await createInternalAttempt(recoveryOrder, recoveryCustomer, failedKey, randomUUID())
  assert.equal(failedAttemptResult.response.status, 201)
  const failedAttempt = failedAttemptResult.body
  const syntheticFailure = {
    eventId: `recovery-fail-${runId}`, attemptId: failedAttempt.attemptId,
    amountMinor: failedAttempt.amountMinor, currency: failedAttempt.currency, outcome: 'failed',
  }
  assert.equal((await postEvent(syntheticFailure)).response.status, 200)
  const retryAttemptResult = await createInternalAttempt(recoveryOrder, recoveryCustomer,
    `late-capture-retry-${runId}`, randomUUID())
  assert.equal(retryAttemptResult.response.status, 201)
  const lateCapture = await postEvent({
    eventId: `recovery-late-capture-${runId}`, attemptId: failedAttempt.attemptId,
    amountMinor: failedAttempt.amountMinor, currency: failedAttempt.currency, outcome: 'captured',
  })
  assert.equal(lateCapture.response.status, 409)
  assert.equal(lateCapture.body.code, 'late_capture_after_failure')
  const blockedRetryCapture = await postEvent({
    eventId: `recovery-blocked-capture-${runId}`, attemptId: retryAttemptResult.body.attemptId,
    amountMinor: retryAttemptResult.body.amountMinor, currency: retryAttemptResult.body.currency, outcome: 'captured',
  })
  assert.equal(blockedRetryCapture.response.status, 409)
  assert.equal(blockedRetryCapture.body.code, 'order_reconciliation_required')
  const thirdAttempt = await createInternalAttempt(recoveryOrder, recoveryCustomer,
    `late-capture-third-${runId}`, randomUUID())
  assert.equal(thirdAttempt.response.status, 409, 'an order cannot start another attempt while capture needs reconciliation')

  await mkdir('/teststate', { recursive: true })
  await writeFile('/teststate/captured-payment.json', JSON.stringify({
    attemptId: attempt.attemptId,
    orderId: order.orderId,
    raceAttemptId: raceRetryAttempt.attemptId,
    raceOrderId: raceOrder.orderId,
    event: successfulEvent,
    signature: signEvent(successfulEvent),
    offerIds: [deniz.id, kiyi.id],
  }), 'utf8')
  await checkpoint('payment simulator and callback journey completed')
  console.log('Verified local payment attempt idempotency, two-seller split, signed amount checks, callback replay and consume-after-capture:', order.orderId)
} finally {
  try {
    await checkoutDb.end()
  } finally {
    await browser.close()
  }
}
