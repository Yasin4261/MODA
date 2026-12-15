import assert from 'node:assert/strict'
import { randomUUID } from 'node:crypto'
import { readFile, writeFile } from 'node:fs/promises'
import { chromium, request as playwrightRequest } from 'playwright'
import { signInApi } from './mfa.mjs'

const baseURL = 'http://storefront'
const slug = process.env.MODA_TEST_SLUG
assert.ok(slug && /^[a-z0-9-]+$/.test(slug), 'Set MODA_TEST_SLUG to the two-seller fixture from journey.mjs')
const runId = slug + '-settlement-' + Date.now().toString(36) + '-' + randomUUID().slice(0, 6)
const fulfillmentFlow = JSON.parse(await readFile('/teststate/fulfillment-flow.json', 'utf8'))
assert.ok(fulfillmentFlow.orderId && fulfillmentFlow.paymentAttemptId && fulfillmentFlow.returnRequestId,
  'the preceding two-boutique fulfillment journey stores its synthetic order, payment and return IDs')
const socialLinks = JSON.parse(await readFile('/teststate/social-links.json', 'utf8'))
assert.ok(socialLinks.conversionOrderId && socialLinks.conversionPaymentAttemptId,
  'the preceding social conversion journey stores its captured order and payment attempt IDs')
const headers = { 'X-Moda-Request': '1' }
const customerPassword = 'Local-settlement-customer-1!'
const customer = await playwrightRequest.newContext({ baseURL })
const seller = await playwrightRequest.newContext({ baseURL })
const admin = await playwrightRequest.newContext({ baseURL })
const operator = await playwrightRequest.newContext({ baseURL })
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })
let operatorUserId
let capabilityGranted = false

function formatDate(year, month, day) {
  return `${year}-${String(month).padStart(2, '0')}-${String(day).padStart(2, '0')}`
}

function currentIstanbulWeek() {
  const parts = Object.fromEntries(new Intl.DateTimeFormat('en-CA', {
    timeZone: 'Europe/Istanbul', year: 'numeric', month: '2-digit', day: '2-digit',
  }).formatToParts(new Date()).map(part => [part.type, part.value]))
  const today = new Date(Date.UTC(Number(parts.year), Number(parts.month) - 1, Number(parts.day)))
  const daysSinceMonday = (today.getUTCDay() + 6) % 7
  const monday = new Date(today.getTime() - daysSinceMonday * 86_400_000)
  const sunday = new Date(monday.getTime() + 6 * 86_400_000)
  return {
    startDate: formatDate(monday.getUTCFullYear(), monday.getUTCMonth() + 1, monday.getUTCDate()),
    endDate: formatDate(sunday.getUTCFullYear(), sunday.getUTCMonth() + 1, sunday.getUTCDate()),
  }
}

async function createCustomer() {
  const email = `settlement-${runId}@example.test`
  const registered = await customer.post('/api/v1/auth/customers/register', {
    headers, data: { email, password: customerPassword, displayName: 'Settlement Fixture' },
  })
  assert.equal(registered.status(), 201)
  let message
  for (let attempt = 0; attempt < 30; attempt++) {
    const response = await fetch('http://mailpit:8025/api/v1/message/latest')
    if (response.ok) {
      const latest = await response.json()
      if (latest.To?.some(recipient => recipient.Address === email) && latest.Text?.includes('verify-email')) {
        message = latest
        break
      }
    }
    await new Promise(resolve => setTimeout(resolve, 300))
  }
  assert.ok(message, 'the synthetic customer verification email arrives')
  const link = message.Text.match(/https?:\/\/[^\s<>]+/)?.[0]
  assert.ok(link)
  const verification = new URL(link)
  const verified = await customer.post('/api/v1/auth/email/verify', {
    headers,
    data: { userId: verification.searchParams.get('userId'), token: verification.searchParams.get('token') },
  })
  assert.equal(verified.status(), 204)
  await signInApi(customer, email, customerPassword, headers)
}

async function createDeliveryAddress() {
  const response = await customer.post('/api/v1/customer/addresses', { headers, data: {
    recipient: 'Settlement Fixture', phone: '+905551112233', countryCode: 'TR',
    city: 'İstanbul', district: 'Kadıköy', neighborhood: 'Moda', postalCode: '34710',
    addressLine1: 'Test Sokak 12', addressLine2: 'Daire 3', deliveryInstructions: 'Sentetik test adresi',
  } })
  assert.equal(response.status(), 201)
  return response.json()
}

async function readProduct() {
  const response = await customer.get('/api/catalog/products/' + slug + '?lang=en', { headers })
  assert.equal(response.status(), 200)
  return response.json()
}

async function waitForOrder(orderId, expectedStatus) {
  const deadline = Date.now() + 15000
  let last
  while (Date.now() < deadline) {
    const response = await customer.get('/api/v1/orders/' + orderId, { headers })
    assert.equal(response.status(), 200)
    last = await response.json()
    if (last.status === expectedStatus) return last
    await new Promise(resolve => setTimeout(resolve, 200))
  }
  assert.fail(`Order did not reach ${expectedStatus}; last state was ${last?.status}`)
}

try {
  await createCustomer()
  const deliveryAddress = await createDeliveryAddress()
  await signInApi(seller, 'deniz', process.env.MODA_DENIZ_PASSWORD || 'deniz-local', headers)
  await signInApi(admin, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local', headers)
  await signInApi(operator, 'operator', process.env.MODA_OPERATOR_PASSWORD || 'operator-local', headers)
  const operatorSession = await (await operator.get('/api/v1/auth/session', { headers })).json()
  assert.equal(operatorSession.role, 'Admin')
  operatorUserId = operatorSession.id

  const product = await readProduct()
  const medium = product.variants.find(variant => variant.label === 'M')
  const offer = medium?.offers.find(item => item.sellerId === 'deniz')
  assert.ok(offer, 'the synthetic fixture includes the Deniz M offer')
  const stocked = await seller.put('/api/v1/seller/offers/' + offer.id, {
    headers, data: { terms: { priceMinor: offer.priceMinor, stock: 10 }, version: offer.version },
  })
  assert.equal(stocked.status(), 204, 'the synthetic seller controls only its own offer stock')

  const added = await customer.put('/api/v1/cart/items/' + offer.id, { headers, data: { quantity: 1 } })
  assert.equal(added.status(), 200)
  const cart = await (await customer.get('/api/v1/cart?lang=en', { headers })).json()
  const quoteResponse = await customer.post('/api/v1/checkout/quote', {
    headers: { ...headers, 'Idempotency-Key': randomUUID() },
    data: { cartVersion: cart.version, addressId: deliveryAddress.id },
  })
  assert.equal(quoteResponse.status(), 200)
  const quote = await quoteResponse.json()
  const placed = await customer.post('/api/v1/orders', {
    headers: { ...headers, 'Idempotency-Key': `settlement-order-${runId}` },
    data: { quoteId: quote.quoteId },
  })
  assert.equal(placed.status(), 202)
  const accepted = await placed.json()
  const awaiting = await waitForOrder(accepted.orderId, 'awaiting_payment')
  assert.equal(awaiting.sellerOrders.length, 1)

  const attemptResponse = await customer.post(`/api/v1/orders/${accepted.orderId}/payment-attempts`, {
    headers: { ...headers, 'Idempotency-Key': `settlement-payment-${runId}` },
  })
  assert.equal(attemptResponse.status(), 200)
  const attempt = await attemptResponse.json()
  const capture = await customer.post(`/api/v1/orders/${accepted.orderId}/payment-attempts/${attempt.attemptId}/simulate`, { headers })
  assert.equal(capture.status(), 200)
  const confirmed = await waitForOrder(accepted.orderId, 'confirmed')
  const sellerOrder = confirmed.sellerOrders[0]
  const line = sellerOrder.lines[0]

  const shipmentResponse = await seller.post(
    `/api/v1/seller/orders/${accepted.orderId}/${sellerOrder.sellerOrderId}/shipments`, {
      headers: { ...headers, 'Idempotency-Key': `settlement-shipment-${runId}` },
      data: { carrier: 'Synthetic Carrier', trackingNumber: `SET-${runId}`,
        items: [{ orderItemId: line.orderItemId, quantity: 1 }] },
    },
  )
  if (shipmentResponse.status() !== 200) {
    const body = (await shipmentResponse.text()).slice(0, 1000)
    throw new Error(`Synthetic shipment creation returned ${shipmentResponse.status()}: ${body}`)
  }
  const shipment = await shipmentResponse.json()
  const delivered = await seller.post(
    `/api/v1/seller/orders/${accepted.orderId}/${sellerOrder.sellerOrderId}/shipments/${shipment.shipmentId}/delivered`,
    { headers },
  )
  assert.equal(delivered.status(), 200)
  const returnRequest = await customer.post(`/api/v1/orders/${accepted.orderId}/returns`, {
    headers: { ...headers, 'Idempotency-Key': `settlement-return-${runId}` },
    data: { reason: 'Synthetic settlement review', items: [{ orderItemId: line.orderItemId, quantity: 1 }] },
  })
  assert.equal(returnRequest.status(), 201)
  assert.equal((await returnRequest.json()).status, 'requested')

  // Settlement is a window-wide report. It includes both captured payment fixtures and
  // the two-boutique order whose delivered-line return was created by fulfillment.mjs.
  const previousPayment = JSON.parse(await readFile('/teststate/captured-payment.json', 'utf8'))
  assert.ok(previousPayment.raceOrderId && previousPayment.raceAttemptId,
    'the payment fixture records the captured callback-race retry for settlement')
  assert.equal(new Set([previousPayment.orderId, previousPayment.raceOrderId, fulfillmentFlow.orderId,
    accepted.orderId, socialLinks.conversionOrderId]).size, 5,
    'the settlement report fixtures refer to five distinct orders')
  const previousAttemptResponse = await fetch(`http://payments:8080/internal/v1/attempts/${previousPayment.attemptId}`, {
    headers: { 'X-Service-Key': process.env.PAYMENTS_KEY, 'X-Moda-Request': '1' },
  })
  assert.equal(previousAttemptResponse.status, 200)
  const previousAttempt = await previousAttemptResponse.json()
  assert.equal(previousAttempt.status, 'captured')
  assert.equal(previousAttempt.orderId, previousPayment.orderId)
  const previousRaceAttemptResponse = await fetch(
    `http://payments:8080/internal/v1/attempts/${previousPayment.raceAttemptId}`, {
      headers: { 'X-Service-Key': process.env.PAYMENTS_KEY, 'X-Moda-Request': '1' },
    })
  assert.equal(previousRaceAttemptResponse.status, 200)
  const previousRaceAttempt = await previousRaceAttemptResponse.json()
  assert.equal(previousRaceAttempt.status, 'captured')
  assert.equal(previousRaceAttempt.orderId, previousPayment.raceOrderId)
  const fulfillmentAttemptResponse = await fetch(
    `http://payments:8080/internal/v1/attempts/${fulfillmentFlow.paymentAttemptId}`, {
      headers: { 'X-Service-Key': process.env.PAYMENTS_KEY, 'X-Moda-Request': '1' },
    })
  assert.equal(fulfillmentAttemptResponse.status, 200)
  const fulfillmentAttempt = await fulfillmentAttemptResponse.json()
  assert.equal(fulfillmentAttempt.status, 'captured')
  assert.equal(fulfillmentAttempt.orderId, fulfillmentFlow.orderId)
  assert.deepEqual(new Set(fulfillmentAttempt.sellerSplits.map(split => split.sellerOrderId)),
    new Set(Object.values(fulfillmentFlow.sellerOrderIds)),
    'the captured two-boutique attempt retains both of the returned order\'s seller splits')
  const socialAttemptResponse = await fetch(
    `http://payments:8080/internal/v1/attempts/${socialLinks.conversionPaymentAttemptId}`, {
      headers: { 'X-Service-Key': process.env.PAYMENTS_KEY, 'X-Moda-Request': '1' },
    })
  assert.equal(socialAttemptResponse.status, 200)
  const socialAttempt = await socialAttemptResponse.json()
  assert.equal(socialAttempt.status, 'captured')
  assert.equal(socialAttempt.orderId, socialLinks.conversionOrderId)
  assert.deepEqual(new Set(socialAttempt.sellerSplits.map(split => split.sellerId)), new Set(['kiyi']),
    'the captured social conversion attempt retains the purchased Kiyi boutique seller split')

  const settlementRoute = '/api/v1/admin/settlement-simulation/runs'
  const window = currentIstanbulWeek()
  const runRequest = { startDate: window.startDate, endDate: window.endDate }
  const deniedBeforeGrant = await operator.post(settlementRoute, { headers, data: runRequest })
  assert.equal(deniedBeforeGrant.status(), 403, 'an Admin without the global settlement capability cannot run the report')

  const grant = await admin.put(`/api/v1/admin/accounts/${operatorUserId}/grants`, {
    headers,
    data: { changes: [{
      capability: 'payments.settlements.simulate', scopeType: 'global', scopeId: '*', granted: true,
      reason: 'Run the synthetic weekly settlement report journey',
    }] },
  })
  assert.equal(grant.status(), 204)
  capabilityGranted = true

  const firstRunResponse = await operator.post(settlementRoute, { headers, data: runRequest })
  assert.equal(firstRunResponse.status(), 201)
  const firstRun = await firstRunResponse.json()
  assert.equal(firstRun.status, 'simulated_snapshot')
  assert.equal(firstRun.window.startDate, window.startDate)
  assert.equal(firstRun.window.endDate, window.endDate)
  assert.equal(firstRun.window.timeZone, 'Europe/Istanbul')
  assert.equal(firstRun.currency, 'TRY')
  const capturedAttempts = [previousAttempt, previousRaceAttempt, fulfillmentAttempt, attempt, socialAttempt]
  assert.equal(firstRun.grossCapturedMinor,
    capturedAttempts.reduce((total, item) => total + item.amountMinor, 0))
  assert.equal(firstRun.unallocatedDeliveryMinor,
    capturedAttempts.reduce((total, item) => total + item.nonSellerAmountMinor, 0))
  assert.equal(firstRun.commission.rateBasisPoints, 0)
  assert.equal(firstRun.commission.totalMinor, 0)
  assert.equal(firstRun.commission.postFirstYearPolicy.includes('Undecided'), true)
  assert.equal(firstRun.providerFees.calculated, false)
  assert.equal(firstRun.providerFees.deducted, false)
  assert.equal(firstRun.moneyTransferExecuted, false)
  assert.equal(firstRun.orders.length, 5)
  assert.equal(new Set(firstRun.orders.map(order => order.orderId)).size, 5,
    'the weekly report contains five distinct captured orders')
  const previousOrderReport = firstRun.orders.find(order => order.orderId === previousPayment.orderId)
  const previousRaceOrderReport = firstRun.orders.find(order => order.orderId === previousPayment.raceOrderId)
  const fulfillmentOrderReport = firstRun.orders.find(order => order.orderId === fulfillmentFlow.orderId)
  const settlementOrderReport = firstRun.orders.find(order => order.orderId === accepted.orderId)
  const socialOrderReport = firstRun.orders.find(order => order.orderId === socialLinks.conversionOrderId)
  assert.ok(previousOrderReport, 'the weekly report includes the prior captured payment in its window')
  assert.equal(previousOrderReport.grossCapturedMinor, previousAttempt.amountMinor)
  assert.equal(previousOrderReport.unallocatedDeliveryMinor, previousAttempt.nonSellerAmountMinor)
  assert.equal(previousOrderReport.returnReviewRequired, false,
    'the earlier payment with no return remains unflagged')
  assert.ok(previousRaceOrderReport, 'the weekly report includes the captured callback-race retry in its window')
  assert.equal(previousRaceOrderReport.grossCapturedMinor, previousRaceAttempt.amountMinor)
  assert.equal(previousRaceOrderReport.unallocatedDeliveryMinor, previousRaceAttempt.nonSellerAmountMinor)
  assert.equal(previousRaceOrderReport.returnReviewRequired, false,
    'the captured callback-race retry with no return remains unflagged')
  assert.equal(fulfillmentOrderReport?.grossCapturedMinor, fulfillmentAttempt.amountMinor)
  assert.equal(fulfillmentOrderReport?.unallocatedDeliveryMinor, fulfillmentAttempt.nonSellerAmountMinor)
  assert.equal(fulfillmentOrderReport?.returnReviewRequired, true,
    'the report flags the same captured two-boutique order whose delivered line was returned')
  assert.equal(settlementOrderReport?.grossCapturedMinor, attempt.amountMinor)
  assert.equal(settlementOrderReport?.unallocatedDeliveryMinor, 6000)
  assert.equal(settlementOrderReport?.returnReviewRequired, true,
    'any recorded return request flags the captured order for human review')
  assert.ok(socialOrderReport, 'the weekly report includes the captured social conversion order')
  assert.equal(socialOrderReport.grossCapturedMinor, socialAttempt.amountMinor)
  assert.equal(socialOrderReport.unallocatedDeliveryMinor, socialAttempt.nonSellerAmountMinor)
  assert.equal(socialOrderReport.returnReviewRequired, false,
    'the captured social conversion with no return remains unflagged')
  assert.equal(firstRun.sellers.length, 2)
  const expectedSellers = new Map()
  for (const capturedAttempt of capturedAttempts) {
    for (const split of capturedAttempt.sellerSplits) {
      const aggregate = expectedSellers.get(split.sellerId) ?? { gross: 0, sellerOrders: new Set() }
      aggregate.gross += split.grossAmountMinor
      aggregate.sellerOrders.add(split.sellerOrderId)
      expectedSellers.set(split.sellerId, aggregate)
    }
  }
  assert.deepEqual(new Set(firstRun.sellers.map(sellerSummary => sellerSummary.sellerId)), new Set(['deniz', 'kiyi']))
  for (const sellerSummary of firstRun.sellers) {
    const expected = expectedSellers.get(sellerSummary.sellerId)
    assert.ok(expected, `the settlement report includes captured seller splits for ${sellerSummary.sellerId}`)
    assert.equal(sellerSummary.grossCapturedMinor, expected.gross)
    assert.equal(sellerSummary.sellerOrderCount, expected.sellerOrders.size)
  }
  assert.ok(firstRun.sellers.every(sellerSummary =>
    sellerSummary.grossBeforeUnknownProviderFeesMinor === sellerSummary.grossCapturedMinor))

  const replayResponse = await operator.post(settlementRoute, { headers, data: runRequest })
  assert.equal(replayResponse.status(), 200)
  const replay = await replayResponse.json()
  assert.deepEqual(replay, firstRun, 'rerunning the same weekly window replays the immutable snapshot')
  const getRun = await operator.get(`${settlementRoute}/${window.startDate}/${window.endDate}`, { headers })
  assert.equal(getRun.status(), 200)
  assert.deepEqual(await getRun.json(), firstRun)

  const operatorState = await operator.storageState()
  for (const viewport of [{ width: 320, height: 844 }, { width: 768, height: 1024 }, { width: 1440, height: 900 }]) {
    const context = await browser.newContext({ baseURL, viewport, storageState: operatorState })
    await context.addInitScript(() => localStorage.setItem('moda.language', 'en'))
    const page = await context.newPage()
    await page.goto('/admin', { waitUntil: 'domcontentloaded' })
    await page.getByRole('heading', { level: 2, name: 'Weekly settlement simulation', exact: true }).waitFor()
    await page.getByRole('button', { name: 'Run simulation', exact: true }).click()
    await page.getByText('Simulation snapshot saved. No funds moved.', { exact: true }).waitFor()
    await page.getByText('Captured totals by boutique', { exact: true }).waitFor()
    const panelSize = await page.locator('.admin-settlement').evaluate(element => ({ width: element.scrollWidth, viewport: element.clientWidth }))
    assert.ok(panelSize.width <= panelSize.viewport + 1, `settlement report overflows its card at ${viewport.width}px`)
    await context.close()
  }

  const invalidWindow = await operator.post(settlementRoute, {
    headers, data: { startDate: window.endDate, endDate: window.startDate },
  })
  assert.equal(invalidWindow.status(), 400, 'a reversed window cannot be reported')

  await writeFile('/teststate/pilot-restart.json', JSON.stringify({
    fulfillment: fulfillmentFlow,
    settlement: { startDate: window.startDate, endDate: window.endDate, report: firstRun },
  }, null, 2), 'utf8')

  console.log('Verified the report-only weekly snapshot includes the returned two-boutique order, first-year 0% commission and idempotent replay:', firstRun.runId)
} catch (error) {
  const detail = String(error instanceof Error ? error.stack ?? error.message : error)
    .split('\n').slice(0, 5).join(' | ').slice(0, 1200)
  const annotation = detail.replace(/%/g, '%25').replace(/\r/g, '%0D')
    .replace(/\n/g, '%0A').replace(/:/g, '%3A').replace(/,/g, '%2C')
  console.log(`::error title=Settlement simulation journey failed::${annotation}`)
  throw error
} finally {
  if (capabilityGranted && operatorUserId) {
    const revoked = await admin.put(`/api/v1/admin/accounts/${operatorUserId}/grants`, {
      headers,
      data: { changes: [{
        capability: 'payments.settlements.simulate', scopeType: 'global', scopeId: '*', granted: false,
        reason: 'Revoke the temporary settlement report test capability',
      }] },
    })
    assert.equal(revoked.status(), 204)
  }
  await Promise.all([customer.dispose(), seller.dispose(), admin.dispose(), operator.dispose()])
  await browser.close()
}
