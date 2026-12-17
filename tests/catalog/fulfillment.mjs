import assert from 'node:assert/strict'
import { randomUUID } from 'node:crypto'
import { mkdir, readFile, writeFile } from 'node:fs/promises'
import { chromium } from 'playwright'
import pg from 'pg'
import { signInPage } from './mfa.mjs'

function checkpoint(phase) {
  console.log(`[fulfillment] ${phase}`)
}

async function withTimeout(promise, timeoutMs, description) {
  let timeout
  try {
    return await Promise.race([
      promise,
      new Promise((_, reject) => {
        timeout = setTimeout(() => reject(new Error(`${description} exceeded ${timeoutMs}ms`)), timeoutMs)
      }),
    ])
  } finally {
    clearTimeout(timeout)
  }
}

checkpoint('module loaded; read journey configuration')
const baseURL = 'http://storefront'
const slug = process.env.MODA_TEST_SLUG
assert.ok(slug && /^[a-z0-9-]+$/.test(slug), 'Set MODA_TEST_SLUG to the product and two-offer fixture from journey.mjs')
const runId = slug + '-fulfillment-' + Date.now().toString(36) + '-' + randomUUID().slice(0, 8)
const headers = { 'X-Moda-Request': '1' }
const customerPassword = 'Local-fulfillment-customer-1!'
checkpoint('test configuration loaded; launching browser')
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })
checkpoint('browser launched; initializing database clients')
let fulfillmentDbConnected = false
let checkoutDbConnected = false
let paymentsDbConnected = false
let returnQueueGrantGranted = false
let returnQueueOperatorId = null
const fulfillmentDb = new pg.Client({
  host: process.env.FULFILLMENT_TEST_DB_HOST || 'fulfillment-db',
  port: Number(process.env.FULFILLMENT_TEST_DB_PORT || 5432),
  database: process.env.FULFILLMENT_TEST_DB_NAME || 'fulfillment',
  user: process.env.FULFILLMENT_TEST_DB_USER || 'fulfillment',
  password: process.env.FULFILLMENT_TEST_DB_PASSWORD || 'fulfillment-local',
  connectionTimeoutMillis: 5000,
})
const checkoutDb = new pg.Client({
  host: process.env.CHECKOUT_TEST_DB_HOST || 'checkout-db',
  port: Number(process.env.CHECKOUT_TEST_DB_PORT || 5432),
  database: process.env.CHECKOUT_TEST_DB_NAME || 'checkout',
  user: process.env.CHECKOUT_TEST_DB_USER || 'checkout',
  password: process.env.CHECKOUT_TEST_DB_PASSWORD || 'checkout-local',
  connectionTimeoutMillis: 5000,
})
const paymentsDb = new pg.Client({
  host: process.env.PAYMENTS_TEST_DB_HOST || 'payments-db',
  port: Number(process.env.PAYMENTS_TEST_DB_PORT || 5432),
  database: process.env.PAYMENTS_TEST_DB_NAME || 'payments',
  user: process.env.PAYMENTS_TEST_DB_USER || 'payments',
  password: process.env.PAYMENTS_TEST_DB_PASSWORD || 'payments-local',
  connectionTimeoutMillis: 5000,
})
checkpoint('database clients configured; journey helpers initialized')

async function assertPersistedAuditEvent({ correlationId, action, actorType, actorId,
  orderId, sellerOrderId = null, resourceId }) {
  const result = await fulfillmentDb.query(`
    SELECT actor_type, actor_id, action, order_id::text AS order_id,
           seller_order_id::text AS seller_order_id, resource_id::text AS resource_id,
           outcome, correlation_id
    FROM fulfillment_audit_events
    WHERE correlation_id = $1 AND action = $2
  `, [correlationId, action])
  assert.equal(result.rowCount, 1, `${action} audit event is persisted exactly once`)
  assert.deepEqual(result.rows[0], {
    actor_type: actorType,
    actor_id: actorId,
    action,
    order_id: orderId,
    seller_order_id: sellerOrderId,
    resource_id: resourceId,
    outcome: 'succeeded',
    correlation_id: correlationId,
  }, `${action} audit event records the successful actor and resource`)
}

async function readReturnAdminAudit(correlationId) {
  const result = await fulfillmentDb.query(`
    SELECT actor_id,actor_type,permission,action,target_type,scope_type,scope_id,
           case_reference,reason_code,outcome,correlation_id,result_count,created_at
    FROM fulfillment_admin_audit_events WHERE correlation_id=$1
  `, [correlationId])
  assert.equal(result.rowCount, 1, 'each authenticated return queue request has one Fulfillment-owned audit row')
  const row = result.rows[0]
  assert.equal(row.permission, 'fulfillment.returns.read')
  assert.equal(row.action, 'return-request-list-read')
  assert.equal(row.target_type, 'return-request-list')
  assert.equal(row.scope_type, 'global')
  assert.equal(row.scope_id, '*')
  assert.match(row.case_reference, /^[A-Za-z0-9][A-Za-z0-9._-]{1,62}[A-Za-z0-9]$/)
  assert.ok([
    'synthetic_return_review', 'invalid_case_context', 'invalid_reason_code',
    'invalid_pagination', 'missing_request_marker', 'denied_role_or_grant',
  ].includes(row.reason_code), 'audit reason is a server-selected allowlisted code')
  return row
}

async function readReturnAdminAuditCount(correlationId) {
  const result = await fulfillmentDb.query(
    'SELECT count(*)::int AS count FROM fulfillment_admin_audit_events WHERE correlation_id=$1',
    [correlationId])
  return result.rows[0].count
}

async function readReturnSnapshot(orderId) {
  const requests = await fulfillmentDb.query(`
    SELECT r.id::text AS id,r.status,count(i.return_request_id)::int AS item_count
    FROM return_requests r LEFT JOIN return_request_items i ON i.return_request_id=r.id
    WHERE r.order_id=$1 GROUP BY r.id,r.status ORDER BY r.id
  `, [orderId])
  const itemCount = await fulfillmentDb.query(`
    SELECT count(*)::int AS count FROM return_request_items WHERE order_id=$1
  `, [orderId])
  return { requests: requests.rows, itemCount: itemCount.rows[0].count }
}

async function readPaymentState(orderId, attemptId) {
  const checkout = await checkoutDb.query(
    'SELECT status,paid_at FROM checkout_orders WHERE id=$1', [orderId])
  const attempt = await paymentsDb.query(
    'SELECT status,captured_at FROM payment_attempts WHERE id=$1 AND order_id=$2', [attemptId, orderId])
  const events = await paymentsDb.query(`
    SELECT outcome,status FROM payment_events WHERE attempt_id=$1 ORDER BY received_at,event_id
  `, [attemptId])
  assert.equal(checkout.rowCount, 1, 'Checkout retains the synthetic order payment snapshot')
  assert.equal(attempt.rowCount, 1, 'Payments retains the captured attempt for this order')
  return {
    order: { status: checkout.rows[0].status, paidAt: checkout.rows[0].paid_at?.toISOString() ?? null },
    attempt: { status: attempt.rows[0].status, capturedAt: attempt.rows[0].captured_at?.toISOString() ?? null },
    events: events.rows,
  }
}

async function formatMoney(page, amountMinor) {
  return page.evaluate(value => new Intl.NumberFormat('tr-TR', {
    style: 'currency', currency: 'TRY',
  }).format(value / 100), amountMinor)
}

async function verifyCheckoutProvenanceMigration() {
  const schema = `checkout_provenance_migration_${randomUUID().replaceAll('-', '')}`
  const migration = await readFile(new URL('./004_order_is_synthetic.sql', import.meta.url), 'utf8')
  const legacyOrderId = randomUUID()
  await checkoutDb.query('BEGIN')
  try {
    await checkoutDb.query(`CREATE SCHEMA ${schema}`)
    await checkoutDb.query(`SET LOCAL search_path TO ${schema}`)
    await checkoutDb.query('CREATE TABLE checkout_orders (id uuid PRIMARY KEY)')
    await checkoutDb.query('INSERT INTO checkout_orders (id) VALUES ($1)', [legacyOrderId])
    await checkoutDb.query(migration)
    const upgraded = await checkoutDb.query('SELECT is_synthetic FROM checkout_orders WHERE id=$1', [legacyOrderId])
    assert.equal(upgraded.rows[0]?.is_synthetic, false,
      'legacy Checkout orders upgrade with safe non-synthetic provenance')
    await checkoutDb.query('INSERT INTO checkout_orders (id) VALUES ($1)', [randomUUID()])
    await assert.rejects(
      checkoutDb.query('UPDATE checkout_orders SET is_synthetic=true WHERE id=$1', [legacyOrderId]),
      error => error.code === '23514',
      'the migration installs an immutable provenance trigger',
    )
  } finally {
    await checkoutDb.query('ROLLBACK')
  }
}

async function verifyFulfillmentReturnQueueMigration() {
  const schema = `fulfillment_return_queue_migration_${randomUUID().replaceAll('-', '')}`
  const migration = await readFile(new URL('./002_synthetic_return_queue.sql', import.meta.url), 'utf8')
  const legacyReturnId = randomUUID()
  await fulfillmentDb.query('BEGIN')
  try {
    await fulfillmentDb.query(`CREATE SCHEMA ${schema}`)
    await fulfillmentDb.query(`SET LOCAL search_path TO ${schema}`)
    await fulfillmentDb.query('CREATE TABLE return_requests (id uuid PRIMARY KEY, created_at timestamptz NOT NULL)')
    await fulfillmentDb.query('INSERT INTO return_requests (id,created_at) VALUES ($1,clock_timestamp())', [legacyReturnId])
    await fulfillmentDb.query(migration)
    const upgraded = await fulfillmentDb.query('SELECT is_synthetic FROM return_requests WHERE id=$1', [legacyReturnId])
    assert.equal(upgraded.rows[0]?.is_synthetic, false,
      'legacy Fulfillment return requests upgrade with safe non-synthetic provenance')
    const auditColumns = await fulfillmentDb.query(`
      SELECT column_name FROM information_schema.columns
      WHERE table_schema=$1 AND table_name='fulfillment_admin_audit_events'
    `, [schema])
    assert.ok(auditColumns.rows.some(row => row.column_name === 'reason_code'))
    assert.equal(auditColumns.rows.some(row => row.column_name === 'reason'), false,
      'the Fulfillment access audit has no free-text reason column')
  } finally {
    await fulfillmentDb.query('ROLLBACK')
  }
}

async function assertReturnAdminDenial(response, actorId, actorType, reasonCode, caseReference = null) {
  const correlationId = response.headers()['x-correlation-id']
  assert.match(correlationId || '', /^[0-9a-f]{32}$/, 'the gateway returns its denied-read correlation ID')
  const audit = await readReturnAdminAudit(correlationId)
  assert.equal(audit.actor_id, actorId)
  assert.equal(audit.actor_type, actorType)
  assert.equal(audit.outcome, 'denied')
  assert.equal(audit.reason_code, reasonCode)
  if (caseReference !== null) assert.equal(audit.case_reference, caseReference)
  return audit
}

async function newPage() {
  return browser.newPage({ baseURL, viewport: { width: 390, height: 844 } })
}

async function followMailpitLink(page, email, path) {
  for (let attempt = 0; attempt < 20; attempt++) {
    const response = await fetch('http://mailpit:8025/api/v1/message/latest')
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

async function createCustomer(label) {
  const page = await newPage()
  const email = `fulfillment-${label}-${runId}@example.test`
  checkpoint(`${label}: open customer sign-up`)
  await page.goto('/sign-in')
  await page.getByRole('button', { name: 'English', exact: true }).click()
  await page.getByRole('link', { name: 'Create a customer account', exact: true }).click()
  await page.getByLabel('Display name').fill('Fulfillment Fixture ' + label)
  await page.getByLabel('Email', { exact: true }).fill(email)
  await page.getByLabel('New password').fill(customerPassword)
  await page.getByRole('button', { name: 'Create account', exact: true }).click()
  await page.getByText('Check your email to verify your account.').waitFor()
  checkpoint(`${label}: account created; open verification link`)
  await followMailpitLink(page, email, '/verify-email')
  await page.getByRole('button', { name: 'Verify email', exact: true }).click()
  await page.getByText('Email verified. You can now sign in.').waitFor()
  checkpoint(`${label}: email verified; sign-in started`)
  await signInPage(page, email, customerPassword)
  checkpoint(`${label}: sign-in complete`)
  const session = await (await page.request.get('/api/v1/auth/session', { headers })).json()
  assert.equal(session.role, 'Customer')
  return page
}

async function createDeliveryAddress(page, label) {
  const response = await page.request.post('/api/v1/customer/addresses', { headers, data: {
    recipient: 'Fulfillment ' + label, phone: '+905551112233', countryCode: 'TR',
    city: 'İstanbul', district: 'Kadıköy', neighborhood: 'Moda', postalCode: '34710',
    addressLine1: 'Test Sokak 12', addressLine2: 'Daire 3', deliveryInstructions: 'Sentetik test adresi',
  } })
  assert.equal(response.status(), 201)
  return response.json()
}

async function signInSeller(account) {
  const page = await newPage()
  checkpoint(`${account}: seller sign-in started`)
  await page.goto('/sign-in')
  await page.getByRole('button', { name: 'English', exact: true }).click()
  await signInPage(page, account, process.env[account === 'deniz' ? 'MODA_DENIZ_PASSWORD' : 'MODA_KIYI_PASSWORD'] || `${account}-local`)
  checkpoint(`${account}: seller sign-in complete`)
  const session = await (await page.request.get('/api/v1/auth/session', { headers })).json()
  assert.equal(session.role, 'Seller')
  return page
}

async function readProduct(page) {
  const response = await page.request.get('/api/catalog/products/' + slug + '?lang=en', { headers })
  assert.equal(response.status(), 200)
  return response.json()
}

async function ensureStock(sellerPage, offer) {
  const onHand = offer.onHand ?? offer.stock
  if (onHand >= 3) return
  const response = await sellerPage.request.put('/api/v1/seller/offers/' + offer.id, {
    headers,
    data: { terms: { priceMinor: offer.priceMinor, stock: 3 }, version: offer.version },
  })
  assert.equal(response.status(), 204, 'each fixture seller can replenish only its own offer')
}

async function waitForOrder(page, orderId, status) {
  const deadline = Date.now() + 15000
  let last
  while (Date.now() < deadline) {
    const response = await page.request.get('/api/v1/orders/' + orderId, { headers })
    assert.equal(response.status(), 200)
    last = await response.json()
    if (last.status === status) return last
    await new Promise(resolve => setTimeout(resolve, 200))
  }
  assert.fail(`Order did not reach ${status}; last status was ${last?.status}`)
}

async function readHorizontalOverflow(page) {
  return page.evaluate(() => {
    const offenders = [...document.querySelectorAll('body *')].map(element => {
      const rect = element.getBoundingClientRect()
      return {
        tag: element.tagName.toLowerCase(),
        className: typeof element.className === 'string' ? element.className : '',
        left: Math.round(rect.left),
        right: Math.round(rect.right),
        text: (element.textContent ?? '').trim().replace(/\s+/g, ' ').slice(0, 70),
      }
    }).filter(element => element.left < -1 || element.right > window.innerWidth + 1)
    return {
      hasOverflow: document.documentElement.scrollWidth > window.innerWidth,
      viewportWidth: window.innerWidth,
      pageWidth: document.documentElement.scrollWidth,
      offenders: offenders.slice(0, 8),
    }
  })
}

async function findSellerOrderCard(page, orderId, sellerOrder) {
  const orderPrefix = orderId.slice(0, 8)
  const card = page.locator('.seller-order-card').filter({ hasText: `Order · ${orderPrefix}` })
  try {
    await card.first().waitFor({ state: 'visible', timeout: 15000 })
  } catch (error) {
    const visibleCards = await page.locator('.seller-order-card').allTextContents()
    throw new Error(
      `${sellerOrder.sellerName}'s order card ${orderPrefix} did not appear; visible cards: ${JSON.stringify(visibleCards)}. ${error.message}`)
  }
  assert.equal(await card.count(), 1,
    `${sellerOrder.sellerName} has one visible card for the current synthetic order`)
  assert.equal((await card.locator('header small').textContent()).trim(), `Order · ${orderPrefix}`,
    `${sellerOrder.sellerName}'s card is the exact current order prefix`)
  await card.getByRole('heading', { name: sellerOrder.sellerName, exact: true }).waitFor()
  return card
}

async function assertSellerShipmentFormResponsive(page, card, sellerName) {
  const form = card.locator('form.shipment-form')
  assert.equal(await form.isVisible(), true, `${sellerName}'s tracking form is available before shipping`)
  for (const width of [320, 768, 1440]) {
    await page.setViewportSize({ width, height: 900 })
    const overflow = await readHorizontalOverflow(page)
    assert.equal(overflow.hasOverflow, false,
      `${sellerName}'s order and tracking form fit at ${width}px; ${JSON.stringify(overflow)}`)
    const controlsFit = await form.locator('input,button').evaluateAll(elements =>
      elements.length >= 4 && elements.every(element => {
        const rect = element.getBoundingClientRect()
        return rect.width > 0 && rect.height > 0 && rect.left >= -1 && rect.right <= window.innerWidth + 1
      }))
    assert.equal(controlsFit, true, `${sellerName}'s tracking controls fit the ${width}px viewport`)
  }
}

async function createShipmentInSellerUi(page, card, orderId, sellerOrder, line, carrier, trackingNumber, quantity) {
  const form = card.locator('form.shipment-form')
  checkpoint(`${sellerOrder.sellerName}: fill tracking form`)
  await form.getByLabel('Carrier').fill(carrier)
  await form.getByLabel('Tracking number').fill(trackingNumber)
  await form.locator(`input[name="qty-${line.orderItemId}"]`).fill(String(quantity))
  const shipmentPath = `/api/v1/seller/orders/${orderId}/${sellerOrder.sellerOrderId}/shipments`
  const isShipmentRequest = request =>
    new URL(request.url()).pathname === shipmentPath && request.method() === 'POST'
  let shipmentRequestObserved = false
  let shipmentResponseStatus = null
  let shipmentRequestFailure = null
  const onShipmentRequest = request => {
    if (isShipmentRequest(request)) shipmentRequestObserved = true
  }
  const onShipmentResponse = response => {
    if (new URL(response.url()).pathname === shipmentPath && response.request().method() === 'POST')
      shipmentResponseStatus = response.status()
  }
  const onShipmentRequestFailed = request => {
    if (isShipmentRequest(request)) shipmentRequestFailure = request.failure()?.errorText ?? 'unknown'
  }
  page.on('request', onShipmentRequest)
  page.on('response', onShipmentResponse)
  page.on('requestfailed', onShipmentRequestFailed)
  const responsePromise = page.waitForResponse(response =>
    new URL(response.url()).pathname === shipmentPath &&
    response.request().method() === 'POST', { timeout: 15000 }).then(
      response => ({ kind: 'response', response }),
      error => ({ kind: 'wait-error', error }),
    )
  let responseTimeout
  const responseTimeoutPromise = new Promise(resolve => {
    responseTimeout = setTimeout(() => resolve({ kind: 'timeout' }), 15000)
  })
  let response
  try {
    checkpoint(`${sellerOrder.sellerName}: submit tracking form`)
    await form.getByRole('button', { name: 'Save tracking', exact: true }).click({ noWaitAfter: true, timeout: 15000 })
    checkpoint(`${sellerOrder.sellerName}: tracking submit dispatched; wait for response`)
    const result = await Promise.race([responsePromise, responseTimeoutPromise])
    if (result.kind !== 'response') {
      const waitError = result.kind === 'wait-error' ? ` waitError=${result.error.message}` : ''
      throw new Error(`Seller shipment response did not arrive; method=POST route=seller-order-shipments ` +
        `requestObserved=${shipmentRequestObserved} responseStatus=${shipmentResponseStatus ?? 'none'} ` +
        `requestFailure=${shipmentRequestFailure ?? 'none'}${waitError}`)
    }
    response = result.response
  } finally {
    clearTimeout(responseTimeout)
    page.off('request', onShipmentRequest)
    page.off('response', onShipmentResponse)
    page.off('requestfailed', onShipmentRequestFailed)
  }
  checkpoint(`${sellerOrder.sellerName}: tracking API response received; status=${response.status()}`)
  assert.equal(response.status(), 200, `${sellerOrder.sellerName} submits tracking through its order form`)
  const correlationId = response.headers()['x-correlation-id']
  assert.match(correlationId || '', /^[0-9a-f]{32}$/,
    `${sellerOrder.sellerName}'s UI shipment returns its persisted correlation ID`)
  const idempotencyKey = response.request().headers()['idempotency-key']
  assert.ok(idempotencyKey, `${sellerOrder.sellerName}'s shipment form sends an idempotency key`)
  checkpoint(`${sellerOrder.sellerName}: read persisted shipment history`)
  const historyResponse = await withTimeout(
    page.request.get(shipmentPath, { headers, timeout: 15000 }),
    15000,
    'Seller shipment history request',
  )
  assert.equal(historyResponse.status(), 200, `${sellerOrder.sellerName} can read its persisted shipment history`)
  const history = await withTimeout(historyResponse.json(), 15000, 'Seller shipment history response body')
  const shipment = history.shipments.find(item => item.trackingNumber === trackingNumber)
  assert.ok(shipment, `${sellerOrder.sellerName}'s submitted shipment is persisted in its own history`)
  checkpoint(`${sellerOrder.sellerName}: persisted shipment history decoded`)
  assert.equal(shipment.status, 'in_transit')
  assert.equal(shipment.items.length, 1)
  assert.equal(shipment.items[0].orderItemId, line.orderItemId)
  assert.equal(shipment.items[0].quantity, quantity)
  checkpoint(`${sellerOrder.sellerName}: wait for rendered shipment card`)
  await card.locator('.shipment-card').filter({ hasText: trackingNumber }).waitFor({ timeout: 15000 })
  checkpoint(`${sellerOrder.sellerName}: tracking response and card visible`)
  return { shipment, correlationId, idempotencyKey }
}

async function markShipmentDeliveredInSellerUi(page, card, orderId, sellerOrder, shipment) {
  const shipmentCard = card.locator('.shipment-card').filter({ hasText: shipment.trackingNumber })
  const shipmentHistoryPath = `/api/v1/seller/orders/${orderId}/${sellerOrder.sellerOrderId}/shipments`
  const deliveredPath = `${shipmentHistoryPath}/${shipment.shipmentId}/delivered`
  const isDeliveryRequest = request =>
    new URL(request.url()).pathname === deliveredPath && request.method() === 'POST'
  let deliveryRequestObserved = false
  let deliveryResponseStatus = null
  let deliveryRequestFailure = null
  const onDeliveryRequest = request => {
    if (isDeliveryRequest(request)) deliveryRequestObserved = true
  }
  const onDeliveryResponse = response => {
    if (new URL(response.url()).pathname === deliveredPath && response.request().method() === 'POST')
      deliveryResponseStatus = response.status()
  }
  const onDeliveryRequestFailed = request => {
    if (isDeliveryRequest(request)) deliveryRequestFailure = request.failure()?.errorText ?? 'unknown'
  }
  page.on('request', onDeliveryRequest)
  page.on('response', onDeliveryResponse)
  page.on('requestfailed', onDeliveryRequestFailed)
  const responsePromise = page.waitForResponse(response =>
    new URL(response.url()).pathname === deliveredPath &&
    response.request().method() === 'POST', { timeout: 15000 }).then(
      response => ({ kind: 'response', response }),
      error => ({ kind: 'wait-error', error }),
    )
  let responseTimeout
  const responseTimeoutPromise = new Promise(resolve => {
    responseTimeout = setTimeout(() => resolve({ kind: 'timeout' }), 15000)
  })
  try {
    checkpoint(`${sellerOrder.sellerName}: mark shipment delivered`)
    await shipmentCard.getByRole('button', { name: 'Mark as delivered', exact: true })
      .click({ noWaitAfter: true, timeout: 15000 })
    checkpoint(`${sellerOrder.sellerName}: delivery click dispatched; wait for response`)
    const result = await Promise.race([responsePromise, responseTimeoutPromise])
    if (result.kind !== 'response') {
      const waitError = result.kind === 'wait-error' ? ` waitError=${result.error.message}` : ''
      throw new Error(`Seller delivery response did not arrive; method=POST route=mark-shipment-delivered ` +
        `requestObserved=${deliveryRequestObserved} responseStatus=${deliveryResponseStatus ?? 'none'} ` +
        `requestFailure=${deliveryRequestFailure ?? 'none'}${waitError}`)
    }
    const response = result.response
    checkpoint(`${sellerOrder.sellerName}: delivery API response received; status=${response.status()}`)
    assert.equal(response.status(), 200, `${sellerOrder.sellerName} reports delivery through its order card`)
    checkpoint(`${sellerOrder.sellerName}: read persisted delivery state`)
    const historyResponse = await withTimeout(
      page.request.get(shipmentHistoryPath, { headers, timeout: 15000 }),
      15000,
      'Seller delivery history request',
    )
    assert.equal(historyResponse.status(), 200, `${sellerOrder.sellerName} can read its delivery history`)
    const history = await withTimeout(historyResponse.json(), 15000, 'Seller delivery history response body')
    const savedShipment = history.shipments.find(item => item.shipmentId === shipment.shipmentId)
    assert.equal(savedShipment?.status, 'delivered',
      `${sellerOrder.sellerName}'s delivery status is persisted in its own shipment history`)
    await shipmentCard.getByText('Reported delivered', { exact: true }).waitFor({ timeout: 15000 })
    checkpoint(`${sellerOrder.sellerName}: delivery confirmed in UI`)
  } finally {
    clearTimeout(responseTimeout)
    page.off('request', onDeliveryRequest)
    page.off('response', onDeliveryResponse)
    page.off('requestfailed', onDeliveryRequestFailed)
  }
}

try {
  checkpoint('journey started; create customer sessions')
  const customer = await createCustomer('buyer')
  const otherCustomer = await createCustomer('other-buyer')
  const deliveryAddress = await createDeliveryAddress(customer, 'buyer')
  const otherAddress = await createDeliveryAddress(otherCustomer, 'other')
  const crossOwnerAddress = await otherCustomer.request.get('/api/v1/customer/addresses', { headers })
  assert.equal(crossOwnerAddress.status(), 200)
  assert.equal((await crossOwnerAddress.json()).items.some(address => address.id === deliveryAddress.id), false,
    'a customer cannot list another customer\'s saved address')
  const customerSession = await (await customer.request.get('/api/v1/auth/session', { headers })).json()
  checkpoint('customer sessions created; create seller sessions')
  const deniz = await signInSeller('deniz')
  const kiyi = await signInSeller('kiyi')
  checkpoint('seller sessions created')
  const product = await readProduct(customer)
  const medium = product.variants.find(variant => variant.label === 'M')
  assert.ok(medium, 'journey.mjs must publish the M variant')
  const denizOffer = medium.offers.find(offer => offer.sellerId === 'deniz')
  const kiyiOffer = medium.offers.find(offer => offer.sellerId === 'kiyi')
  assert.ok(denizOffer && kiyiOffer, 'journey.mjs must create both M seller offers')
  await ensureStock(deniz, denizOffer)
  await ensureStock(kiyi, kiyiOffer)

  for (const [offer, quantity] of [[denizOffer, 2], [kiyiOffer, 1]]) {
    const response = await customer.request.put('/api/v1/cart/items/' + offer.id, { headers, data: { quantity } })
    assert.equal(response.status(), 200)
  }
  const cart = await (await customer.request.get('/api/v1/cart', { headers })).json()
  const quoteResponse = await customer.request.post('/api/v1/checkout/quote', {
    headers: { ...headers, 'Idempotency-Key': randomUUID() },
    data: { cartVersion: cart.version, addressId: deliveryAddress.id },
  })
  assert.equal(quoteResponse.status(), 200)
  const quote = await quoteResponse.json()
  const orderResponse = await customer.request.post('/api/v1/orders', {
    headers: { ...headers, 'Idempotency-Key': randomUUID() },
    data: { quoteId: quote.quoteId },
  })
  assert.equal(orderResponse.status(), 202)
  const accepted = await orderResponse.json()
  const awaitingPayment = await waitForOrder(customer, accepted.orderId, 'awaiting_payment')
  assert.deepEqual(awaitingPayment.sellerOrders.map(order => order.sellerId).sort(), ['deniz', 'kiyi'])
  const unpaidItem = awaitingPayment.sellerOrders[0].lines[0].orderItemId
  const unpaidReview = await customer.request.post('/api/v1/order-items/' + unpaidItem + '/review', {
    headers, data: { rating: 5, comment: 'Unpaid review must be denied' },
  })
  assert.equal(unpaidReview.status(), 404, 'unpaid orders cannot be reviewed')


  const paymentAttempt = await customer.request.post(`/api/v1/orders/${accepted.orderId}/payment-attempts`, {
    headers: { ...headers, 'Idempotency-Key': randomUUID() },
  })
  assert.equal(paymentAttempt.status(), 200)
  const attempt = await paymentAttempt.json()
  const capture = await customer.request.post(
    `/api/v1/orders/${accepted.orderId}/payment-attempts/${attempt.attemptId}/simulate`, { headers },
  )
  assert.equal(capture.status(), 200, 'the local simulator confirms the synthetic purchase')
  const confirmed = await waitForOrder(customer, accepted.orderId, 'confirmed')
  checkpoint('checkout payment captured and seller orders confirmed')
  const denizOrder = confirmed.sellerOrders.find(order => order.sellerId === 'deniz')
  const kiyiOrder = confirmed.sellerOrders.find(order => order.sellerId === 'kiyi')
  const denizLine = denizOrder.lines[0]
  const kiyiLine = kiyiOrder.lines[0]
  assert.equal(denizLine.quantity, 2)
  assert.equal(kiyiLine.quantity, 1)
  assert.equal(confirmed.deliveryAddress.neighborhood, 'Moda', 'the customer order retains its delivery snapshot')

  const denizOrdersResponse = await deniz.request.get('/api/v1/seller/orders', { headers })
  assert.equal(denizOrdersResponse.status(), 200)
  const denizOrders = (await denizOrdersResponse.json()).items
  const currentDenizOrders = denizOrders.filter(order => order.orderId === accepted.orderId)
  assert.deepEqual(currentDenizOrders.map(order => order.sellerId), ['deniz'])
  assert.equal(currentDenizOrders[0].deliveryAddress.neighborhood, 'Moda', 'a boutique receives its own delivery destination')
  assert.equal(currentDenizOrders.some(order => order.sellerOrderId === kiyiOrder.sellerOrderId), false,
    'a boutique does not receive the other boutique\'s seller order or address projection')
  const kiyiOrdersResponse = await kiyi.request.get('/api/v1/seller/orders', { headers })
  assert.equal(kiyiOrdersResponse.status(), 200)
  const kiyiOrders = (await kiyiOrdersResponse.json()).items
  const currentKiyiOrders = kiyiOrders.filter(order => order.orderId === accepted.orderId)
  assert.deepEqual(currentKiyiOrders.map(order => order.sellerId), ['kiyi'])
  assert.equal(currentKiyiOrders[0].deliveryAddress.neighborhood, 'Moda')

  const shipmentUrl = `/api/v1/seller/orders/${accepted.orderId}/${denizOrder.sellerOrderId}/shipments`
  checkpoint('Deniz: open orders and shipping')
  await deniz.goto('/seller')
  await deniz.getByRole('button', { name: 'Orders and shipping' }).click()
  await deniz.getByRole('heading', { name: 'Orders and shipping' }).waitFor()
  const denizOrderCard = await findSellerOrderCard(deniz, accepted.orderId, denizOrder)
  checkpoint('Deniz: exact order card loaded')
  await assertSellerShipmentFormResponsive(deniz, denizOrderCard, denizOrder.sellerName)
  const shipmentInput = {
    carrier: 'Synthetic Carrier',
    trackingNumber: `SYN-${runId}`,
    items: [{ orderItemId: denizLine.orderItemId, quantity: 1 }],
  }
  const denizUiShipment = await createShipmentInSellerUi(
    deniz, denizOrderCard, accepted.orderId, denizOrder, denizLine,
    shipmentInput.carrier, shipmentInput.trackingNumber, shipmentInput.items[0].quantity)
  const shipment = denizUiShipment.shipment
  checkpoint('Deniz: shipment created through seller UI')
  const shipmentAuditCorrelation = denizUiShipment.correlationId
  assert.equal(shipment.items[0].quantity, 1, 'the seller form can ship part of its two-piece line')

  const crossSeller = await deniz.request.post(
    `/api/v1/seller/orders/${accepted.orderId}/${kiyiOrder.sellerOrderId}/shipments`, {
      headers: { ...headers, 'Idempotency-Key': randomUUID() },
      data: { carrier: 'Synthetic Carrier', trackingNumber: `CROSS-${runId}`,
        items: [{ orderItemId: kiyiLine.orderItemId, quantity: 1 }] },
    },
  )
  assert.equal(crossSeller.status(), 404, 'one seller cannot resolve the other seller order or its address')

  const overflowingShipment = await deniz.request.post(shipmentUrl, {
    headers: { ...headers, 'Idempotency-Key': randomUUID() },
    data: { ...shipmentInput, trackingNumber: `OVER-${runId}`,
      items: [{ orderItemId: denizLine.orderItemId, quantity: 2147483647 }] },
  })
  assert.equal(overflowingShipment.status(), 409,
    'an oversized shipment cannot bypass the remaining-quantity check after a partial shipment')
  const denizShipmentsAfterOverflow = await deniz.request.get(
    `/api/v1/seller/orders/${accepted.orderId}/${denizOrder.sellerOrderId}/shipments`, { headers },
  )
  assert.equal(denizShipmentsAfterOverflow.status(), 200)
  assert.equal((await denizShipmentsAfterOverflow.json()).shipments.length, 1,
    'a rejected oversized shipment is not persisted')

  await kiyi.goto('/seller')
  await kiyi.getByRole('button', { name: 'Orders and shipping' }).click()
  await kiyi.getByRole('heading', { name: 'Orders and shipping' }).waitFor()
  const kiyiOrderCard = await findSellerOrderCard(kiyi, accepted.orderId, kiyiOrder)
  checkpoint('Kıyı: exact order card loaded')
  await assertSellerShipmentFormResponsive(kiyi, kiyiOrderCard, kiyiOrder.sellerName)
  const kiyiUiShipment = await createShipmentInSellerUi(
    kiyi, kiyiOrderCard, accepted.orderId, kiyiOrder, kiyiLine, 'Synthetic Carrier', `KIYI-${runId}`, 1)
  const kiyiShipment = kiyiUiShipment.shipment
  checkpoint('Kıyı: shipment created through seller UI')

  const crossSellerShipmentRead = await deniz.request.get(
    `/api/v1/seller/orders/${accepted.orderId}/${kiyiOrder.sellerOrderId}/shipments`, { headers },
  )
  assert.equal(crossSellerShipmentRead.status(), 404,
    'one seller cannot read another boutique\'s shipment history')

  const shipmentKey = denizUiShipment.idempotencyKey
  const replayResponse = await deniz.request.post(shipmentUrl, {
    headers: { ...headers, 'Idempotency-Key': shipmentKey }, data: shipmentInput,
  })
  assert.equal(replayResponse.status(), 200)
  assert.equal((await replayResponse.json()).shipmentId, shipment.shipmentId,
    'the API replays the exact shipment created through the seller form')
  const reusedKey = await deniz.request.post(shipmentUrl, {
    headers: { ...headers, 'Idempotency-Key': shipmentKey },
    data: { ...shipmentInput, trackingNumber: `CHANGED-${runId}` },
  })
  assert.equal(reusedKey.status(), 409, 'same key with a changed payload conflicts')

  await markShipmentDeliveredInSellerUi(kiyi, kiyiOrderCard, accepted.orderId, kiyiOrder, kiyiShipment)
  await markShipmentDeliveredInSellerUi(deniz, denizOrderCard, accepted.orderId, denizOrder, shipment)
  checkpoint('both boutique shipments are delivered')

  const customerShipmentsResponse = await customer.request.get(`/api/v1/orders/${accepted.orderId}/shipments`, { headers })
  assert.equal(customerShipmentsResponse.status(), 200)
  const customerShipments = await customerShipmentsResponse.json()
  assert.equal(customerShipments.shipments.length, 2)
  assert.deepEqual(customerShipments.shipments.map(item => item.sellerId).sort(), ['deniz', 'kiyi'])
  assert.ok(customerShipments.shipments.every(item => item.status === 'delivered'))
  checkpoint('customer: open order tracking and return page')
  await customer.goto(`/orders/${accepted.orderId}`, { waitUntil: 'domcontentloaded' })
  checkpoint('customer: order page DOM loaded; verify visible content')
  await customer.getByRole('heading', { name: 'Boutique shipping and tracking' }).waitFor()
  await customer.getByText(`SYN-${runId}`).waitFor()
  await customer.getByText(`KIYI-${runId}`).waitFor()
  await customer.getByRole('heading', { name: 'Request a return' }).waitFor()
  const merchandiseSubtotalMinor = confirmed.sellerOrders.reduce((total, sellerOrder) =>
    total + sellerOrder.merchandiseSubtotalMinor, 0)
  const sellerDeliveryTotalMinor = confirmed.sellerOrders.reduce((total, sellerOrder) =>
    total + sellerOrder.deliveryFeeMinor, 0)
  assert.equal(confirmed.merchandiseSubtotalMinor, merchandiseSubtotalMinor,
    'the order merchandise total equals the sum of the boutique line groups')
  assert.ok(confirmed.sellerOrders.every(sellerOrder => sellerOrder.deliveryFeeMinor > 0),
    'each boutique order includes its own positive synthetic delivery fee')
  assert.equal(confirmed.deliverySubtotalMinor, sellerDeliveryTotalMinor,
    'the order delivery total equals the sum of the two boutique delivery fees')
  assert.equal(confirmed.payableTotalMinor, merchandiseSubtotalMinor + sellerDeliveryTotalMinor,
    'the grand total equals merchandise plus each boutique delivery fee')
  const visibleSellerGroups = customer.locator('.cart-group')
  assert.equal(await visibleSellerGroups.count(), confirmed.sellerOrders.length,
    'the customer sees a separate order breakdown for each boutique')
  for (const sellerOrder of confirmed.sellerOrders) {
    const group = visibleSellerGroups.filter({ hasText: sellerOrder.sellerName })
    assert.equal(await group.count(), 1, `${sellerOrder.sellerName} has one visible order breakdown`)
    await group.getByRole('heading', { name: sellerOrder.sellerName, exact: true }).waitFor()
    assert.equal(await group.locator('ul > li').count(), sellerOrder.lines.length,
      `${sellerOrder.sellerName}'s purchased lines are visible in the order breakdown`)
    for (const line of sellerOrder.lines) {
      const lineRow = group.locator('ul > li').filter({ hasText: line.productName })
      assert.equal(await lineRow.count(), 1, `${line.productName} appears under ${sellerOrder.sellerName}`)
      const lineText = await lineRow.textContent()
      assert.ok(lineText.includes(line.variantLabel), `${sellerOrder.sellerName}'s order line shows its variant`)
      assert.ok(lineText.includes(`${line.quantity} ×`), `${sellerOrder.sellerName}'s order line shows its quantity`)
      assert.equal((await lineRow.locator('strong').textContent()).trim(),
        await formatMoney(customer, line.lineSubtotalMinor),
        `${sellerOrder.sellerName}'s visible line amount matches its order snapshot`)
    }
    const feeRow = group.locator('.delivery-total-line')
    assert.equal(await feeRow.count(), 1, `${sellerOrder.sellerName} has a visible per-boutique delivery fee`)
    assert.ok((await feeRow.textContent()).includes('Delivery fee'))
    assert.equal((await feeRow.locator('strong').textContent()).trim(),
      await formatMoney(customer, sellerOrder.deliveryFeeMinor),
      `${sellerOrder.sellerName}'s visible fee matches its seller-order snapshot`)
  }
  const deliveryTotalRow = customer.locator('.delivery-total-line').last()
  assert.ok((await deliveryTotalRow.textContent()).includes('Delivery total'))
  assert.equal((await deliveryTotalRow.locator('strong').textContent()).trim(),
    await formatMoney(customer, confirmed.deliverySubtotalMinor),
    'the visible delivery total matches the order snapshot')
  const payableTotal = customer.locator('.checkout-grand-total')
  assert.ok((await payableTotal.textContent()).includes('Payable total'))
  assert.equal((await payableTotal.locator('strong').textContent()).trim(),
    await formatMoney(customer, confirmed.payableTotalMinor),
    'the visible grand total matches the confirmed order')

  const returnForm = customer.locator('.return-request-form')
  checkpoint('customer order breakdown and return form loaded')
  await customer.getByText('You can record a return request here. This does not approve a return or issue a refund.',
    { exact: true }).waitFor()
  for (const width of [320, 768, 1440]) {
    await customer.setViewportSize({ width, height: 900 })
    const overflow = await readHorizontalOverflow(customer)
    assert.equal(overflow.hasOverflow, false,
      `customer tracking and returns fit at ${width}px; ${JSON.stringify(overflow)}`)
    assert.equal(await returnForm.isVisible(), true, `the customer return form is visible at ${width}px`)
    const controlsFit = await returnForm.locator('select,input,textarea,button').evaluateAll(elements =>
      elements.length === 4 && elements.every(element => {
        const rect = element.getBoundingClientRect()
        return rect.width > 0 && rect.height > 0 && rect.left >= -1 && rect.right <= window.innerWidth + 1
      }))
    assert.equal(controlsFit, true, `all return controls fit the ${width}px viewport`)
  }

  const otherCustomerView = await otherCustomer.request.get(`/api/v1/orders/${accepted.orderId}/shipments`, { headers })
  assert.equal(otherCustomerView.status(), 404, 'another customer cannot view this order shipment')

  await fulfillmentDb.connect()
  fulfillmentDbConnected = true
  await checkoutDb.connect()
  checkoutDbConnected = true
  await paymentsDb.connect()
  paymentsDbConnected = true
  const paymentStateBeforeUiReturn = await readPaymentState(accepted.orderId, attempt.attemptId)
  assert.equal(paymentStateBeforeUiReturn.order.status, 'confirmed')
  assert.ok(paymentStateBeforeUiReturn.order.paidAt, 'Checkout records the captured payment time')
  assert.equal(paymentStateBeforeUiReturn.attempt.status, 'captured')
  assert.ok(paymentStateBeforeUiReturn.attempt.capturedAt, 'Payments records the capture time')
  assert.deepEqual(paymentStateBeforeUiReturn.events, [{ outcome: 'captured', status: 'processed' }],
    'Payments contains one processed capture event before the customer submits a return request')

  await returnForm.getByLabel('Delivered item').selectOption(kiyiLine.orderItemId)
  assert.equal(await returnForm.getByLabel('Delivered item').inputValue(), kiyiLine.orderItemId,
    'the customer can select the other boutique\'s delivered line in the UI')
  await returnForm.getByLabel('Quantity to return').fill('1')
  await returnForm.getByLabel('Reason for return').fill('Synthetic return submitted from the customer order page')
  const uiReturnRequestPromise = customer.waitForResponse(response =>
    new URL(response.url()).pathname === `/api/v1/orders/${accepted.orderId}/returns` &&
    response.request().method() === 'POST', { timeout: 15000 })
  checkpoint('customer: submit return request from order page')
  const attemptedRefunds = []
  customer.on('request', request => {
    if (request.method() !== 'GET' && /refund/i.test(new URL(request.url()).pathname))
      attemptedRefunds.push(request.url())
  })
  await returnForm.getByRole('button', { name: 'Send return request', exact: true }).click()
  const uiReturnResponse = await uiReturnRequestPromise
  checkpoint('customer: return response received; verify persisted state and payment invariance')
  assert.equal(uiReturnResponse.status(), 201, 'the customer form submits a return request through the storefront')
  const uiReturnCorrelation = uiReturnResponse.headers()['x-correlation-id']
  assert.match(uiReturnCorrelation || '', /^[0-9a-f]{32}$/,
    'the customer UI return request returns its persisted correlation ID')
  const secondReturnRequest = await uiReturnResponse.json()
  assert.equal(secondReturnRequest.status, 'requested', 'the customer UI records a request without approving it')
  assert.deepEqual(secondReturnRequest.items.map(item => ({
    orderItemId: item.orderItemId, sellerOrderId: item.sellerOrderId, sellerId: item.sellerId, quantity: item.quantity,
  })), [{ orderItemId: kiyiLine.orderItemId, sellerOrderId: kiyiOrder.sellerOrderId, sellerId: 'kiyi', quantity: 1 }],
  'the UI request is scoped to Kıyı Studio\'s delivered line and exact quantity')
  await returnForm.getByRole('status').filter({
    hasText: 'Return request received. No refund has been issued.',
  }).waitFor()
  await returnForm.getByRole('status').filter({ hasText: 'Return request recorded.' }).waitFor()
  assert.deepEqual(attemptedRefunds, [], 'submitting a return request does not call a refund mutation')
  const persistedUiReturn = await fulfillmentDb.query(`
    SELECT r.status,r.order_id::text AS order_id,r.is_synthetic,
           i.order_item_id::text AS order_item_id,i.seller_order_id::text AS seller_order_id,
           i.seller_id,i.quantity
    FROM return_requests r JOIN return_request_items i ON i.return_request_id=r.id
    WHERE r.id=$1
  `, [secondReturnRequest.returnRequestId])
  assert.deepEqual(persistedUiReturn.rows, [{
    status: 'requested', order_id: accepted.orderId, is_synthetic: true,
    order_item_id: kiyiLine.orderItemId, seller_order_id: kiyiOrder.sellerOrderId,
    seller_id: 'kiyi', quantity: 1,
  }], 'Fulfillment persists the UI return request with the exact delivered seller line and quantity')
  const paymentStateAfterUiReturn = await readPaymentState(accepted.orderId, attempt.attemptId)
  assert.deepEqual(paymentStateAfterUiReturn, paymentStateBeforeUiReturn,
    'the return request leaves the order confirmed, payment captured, and payment event history unchanged')

  const returnInput = {
    reason: 'Synthetic partial return <script>alert(1)</script> customer@example.test',
    items: [{ orderItemId: denizLine.orderItemId, quantity: 1 }],
  }
  const returnKey = randomUUID()
  const returnUrl = `/api/v1/orders/${accepted.orderId}/returns`
  const returnResponse = await customer.request.post(returnUrl, {
    headers: { ...headers, 'Idempotency-Key': returnKey }, data: returnInput,
  })
  assert.equal(returnResponse.status(), 201)
  const returnAuditCorrelation = returnResponse.headers()['x-correlation-id']
  assert.match(returnAuditCorrelation || '', /^[0-9a-f]{32}$/, 'the gateway returns its persisted return correlation ID')
  const returnRequest = await returnResponse.json()
  assert.equal(returnRequest.status, 'requested', 'the customer request is recorded without issuing a refund')
  assert.equal(returnRequest.items[0].quantity, 1)
  const returnReplay = await customer.request.post(returnUrl, {
    headers: { ...headers, 'Idempotency-Key': returnKey }, data: returnInput,
  })
  assert.equal(returnReplay.status(), 201)
  assert.equal((await returnReplay.json()).returnRequestId, returnRequest.returnRequestId)
  const returnKeyConflict = await customer.request.post(returnUrl, {
    headers: { ...headers, 'Idempotency-Key': returnKey },
    data: { ...returnInput, reason: 'Changed reason' },
  })
  assert.equal(returnKeyConflict.status(), 409, 'a reused return key with a changed payload conflicts')
  const returnTooMany = await customer.request.post(returnUrl, {
    headers: { ...headers, 'Idempotency-Key': randomUUID() },
    data: { ...returnInput, items: [{ orderItemId: denizLine.orderItemId, quantity: 2 }] },
  })
  assert.equal(returnTooMany.status(), 409, 'requested returns cannot exceed the delivered quantity')
  const overflowingReturn = await customer.request.post(returnUrl, {
    headers: { ...headers, 'Idempotency-Key': randomUUID() },
    data: { ...returnInput, items: [{ orderItemId: denizLine.orderItemId, quantity: 2147483647 }] },
  })
  assert.equal(overflowingReturn.status(), 409,
    'an oversized return cannot bypass the remaining-quantity check after a partial return')
  const otherCustomerReturn = await otherCustomer.request.post(returnUrl, {
    headers: { ...headers, 'Idempotency-Key': randomUUID() }, data: returnInput,
  })
  assert.equal(otherCustomerReturn.status(), 404, 'another customer cannot request a return for this order')
  const otherCustomerReturnRead = await otherCustomer.request.get(returnUrl, { headers })
  assert.equal(otherCustomerReturnRead.status(), 404, 'another customer cannot read this order\'s return requests')

  await verifyCheckoutProvenanceMigration()
  await verifyFulfillmentReturnQueueMigration()
  await assertPersistedAuditEvent({
    correlationId: shipmentAuditCorrelation,
    action: 'shipment-created',
    actorType: 'seller',
    actorId: 'deniz',
    orderId: accepted.orderId,
    sellerOrderId: denizOrder.sellerOrderId,
    resourceId: shipment.shipmentId,
  })
  await assertPersistedAuditEvent({
    correlationId: kiyiUiShipment.correlationId,
    action: 'shipment-created',
    actorType: 'seller',
    actorId: 'kiyi',
    orderId: accepted.orderId,
    sellerOrderId: kiyiOrder.sellerOrderId,
    resourceId: kiyiShipment.shipmentId,
  })
  await assertPersistedAuditEvent({
    correlationId: uiReturnCorrelation,
    action: 'return-requested',
    actorType: 'customer',
    actorId: customerSession.id,
    orderId: accepted.orderId,
    resourceId: secondReturnRequest.returnRequestId,
  })
  await assertPersistedAuditEvent({
    correlationId: returnAuditCorrelation,
    action: 'return-requested',
    actorType: 'customer',
    actorId: customerSession.id,
    orderId: accepted.orderId,
    resourceId: returnRequest.returnRequestId,
  })

  const checkoutProvenance = await checkoutDb.query(
    'SELECT is_synthetic FROM checkout_orders WHERE id=$1', [accepted.orderId])
  assert.equal(checkoutProvenance.rows[0]?.is_synthetic, true,
    'Checkout derives immutable synthetic provenance from the Development-only payment simulator')
  await checkoutDb.query('BEGIN')
  try {
    await checkoutDb.query('UPDATE checkout_orders SET is_synthetic=false WHERE id=$1', [accepted.orderId])
    assert.fail('Checkout synthetic provenance must be immutable after order creation')
  } catch (error) {
    assert.equal(error.code, '23514', 'the database trigger rejects provenance changes')
  } finally {
    await checkoutDb.query('ROLLBACK')
  }
  const fulfillmentProvenance = await fulfillmentDb.query(
    'SELECT is_synthetic FROM return_requests WHERE id=ANY($1::uuid[]) ORDER BY id',
    [[returnRequest.returnRequestId, secondReturnRequest.returnRequestId]])
  assert.equal(fulfillmentProvenance.rowCount, 2)
  assert.ok(fulfillmentProvenance.rows.every(row => row.is_synthetic === true),
    'Fulfillment copies the Checkout provenance onto each request')

  const returnSnapshotBeforeReads = await readReturnSnapshot(accepted.orderId)
  const caseReferenceSuffix = randomUUID().replaceAll('-', '').slice(0, 24)
    .replace(/\d/g, digit => String.fromCharCode(71 + Number(digit)))
  const caseReference = `CASE-${caseReferenceSuffix}`
  assert.match(caseReference, /^CASE-[a-p]{24}$/i,
    'synthetic case references stay alphabetic and cannot resemble a payment number')
  const caseHeaders = { ...headers, 'X-Moda-Case-Reference': caseReference,
    'X-Moda-Reason-Code': 'synthetic_return_review' }
  const adminPage = await newPage()
  const operatorPage = await newPage()
  const anonymousPage = await newPage()
  try {
    checkpoint('Admin and operator: sign-in started')
    await signInPage(adminPage, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local')
    await signInPage(operatorPage, 'operator', process.env.MODA_OPERATOR_PASSWORD || 'operator-local')
    checkpoint('Admin and operator: sign-in complete; open Admin UI')
    // A paid order item can be reviewed only by its customer. Moderation controls publication.
    await withTimeout((async () => {
      checkpoint('Reviews: verify ownership and create')
      const reviewPath = '/api/v1/order-items/' + denizLine.orderItemId + '/review'
      const reviewInput = { rating: 4, comment: 'Synthetic verified review ' + runId }
      const crossReview = await otherCustomer.request.post(reviewPath, { headers, data: reviewInput })
      assert.equal(crossReview.status(), 404)
      const invalidReview = await customer.request.post(reviewPath, { headers, data: { rating: 6, comment: 'Invalid' } })
      assert.equal(invalidReview.status(), 400)
      const createdReview = await customer.request.post(reviewPath, { headers, data: reviewInput })
      assert.equal(createdReview.status(), 200)
      const review = await createdReview.json()
      assert.equal(review.status, 'pending')
      const replayReview = await customer.request.post(reviewPath, { headers, data: reviewInput })
      assert.equal((await replayReview.json()).id, review.id, 'replay returns the same review')
      assert.equal((await otherCustomer.request.put('/api/v1/me/reviews/' + review.id, {
        headers, data: { ...reviewInput, version: review.version },
      })).status(), 404)
      assert.equal((await otherCustomer.request.delete('/api/v1/me/reviews/' + review.id, { headers })).status(), 404)
      checkpoint('Reviews: verify pending queue and customer editor')
      assert.equal((await operatorPage.request.get('/api/v1/admin/reviews', { headers })).status(), 403)
      const pendingReviews = await adminPage.request.get('/api/v1/admin/reviews', { headers })
      assert.equal(pendingReviews.status(), 200)
      assert.ok((await pendingReviews.json()).items.some(item => item.id === review.id))
      const publicReviewPath = '/api/v1/products/' + review.productId + '/reviews'
      const beforeReview = await (await customer.request.get(publicReviewPath)).json()
      assert.ok(!beforeReview.items.some(item => item.id === review.id), 'pending reviews are private')
      await customer.goto('/orders/' + accepted.orderId)
      const editor = customer.locator('details.review-editor').first()
      await editor.locator('summary').click()
      await editor.getByText('Review status: pending').waitFor()
      checkpoint('Reviews: approve and verify public display')
      await adminPage.goto('/admin', { waitUntil: 'domcontentloaded', timeout: 15000 })
      checkpoint('Reviews: Admin page loaded')
      await adminPage.getByRole('button', { name: 'Load pending reviews' }).click({ timeout: 15000 })
      checkpoint('Reviews: pending queue requested')
      const reviewRow = adminPage.locator('.review-panel li').filter({ hasText: reviewInput.comment })
      await reviewRow.waitFor({ timeout: 15000 })
      checkpoint('Reviews: pending row visible')
      for (const width of [320, 768, 1440]) {
        await adminPage.setViewportSize({ width, height: 900 })
        assert.ok(await reviewRow.getByRole('button', { name: 'Approve review' }).isVisible())
      }
      await adminPage.setViewportSize({ width: 390, height: 844 })
      const [approved] = await Promise.all([
        adminPage.waitForResponse(response =>
          response.url().includes('/api/v1/admin/reviews/' + review.id + '/decisions') && response.request().method() === 'POST',
        { timeout: 15000 }),
        reviewRow.getByRole('button', { name: 'Approve review' }).click({ timeout: 15000 }),
      ])
      assert.equal(approved.status(), 200)
      checkpoint('Reviews: approval response received')
      const approvedResponse = await customer.request.get('/api/v1/me/reviews/by-order-item/' + denizLine.orderItemId,
        { timeout: 15000 })
      assert.equal(approvedResponse.status(), 200)
      const approvedReview = await withTimeout(approvedResponse.json(), 15000, 'Approved review response')
      assert.equal(approvedReview.status, 'approved')
      checkpoint('Reviews: approved state persisted')
      const publicResponse = await customer.request.get(publicReviewPath, { timeout: 15000 })
      assert.equal(publicResponse.status(), 200)
      const published = await withTimeout(publicResponse.json(), 15000, 'Public review response')
      checkpoint('Reviews: public API response received')
      const publicReview = published.items.find(item => item.id === review.id)
      await customer.goto('/products/' + slug, { waitUntil: 'domcontentloaded', timeout: 15000 })
      await customer.getByText(reviewInput.comment, { exact: true }).waitFor({ timeout: 15000 })
      assert.ok(publicReview)
      assert.deepEqual(Object.keys(publicReview).sort(), ['comment', 'createdAt', 'id', 'rating'], 'public response omits private IDs')
      checkpoint('Reviews: verify version conflicts, editing and deletion')
      const staleDecision = await adminPage.request.post('/api/v1/admin/reviews/' + review.id + '/decisions', {
        headers, data: { decision: 'rejected', version: review.version },
      })
      assert.equal(staleDecision.status(), 409)
      const edited = await customer.request.put('/api/v1/me/reviews/' + review.id, {
        headers, data: { rating: 5, comment: 'Edited ' + runId, version: approvedReview.version },
      })
      assert.equal(edited.status(), 200)
      const editedReview = await edited.json()
      assert.equal(editedReview.status, 'pending')
      const afterEdit = await (await customer.request.get(publicReviewPath)).json()
      assert.ok(!afterEdit.items.some(item => item.id === review.id), 'edits require fresh moderation')
      const rejected = await adminPage.request.post('/api/v1/admin/reviews/' + review.id + '/decisions', {
        headers, data: { decision: 'rejected', version: editedReview.version },
      })
      assert.equal(rejected.status(), 200)
      assert.equal((await customer.request.delete('/api/v1/me/reviews/' + review.id, { headers })).status(), 204)
      assert.equal((await customer.request.get('/api/v1/me/reviews/by-order-item/' + denizLine.orderItemId)).status(), 404)
      const reviewDb = new pg.Client({ host: 'engagement-db', database: 'engagement', user: 'engagement',
        password: process.env.ENGAGEMENT_TEST_DB_PASSWORD, connectionTimeoutMillis: 5000, query_timeout: 10000 })
      await reviewDb.connect()
      try {
        const audit = await reviewDb.query('SELECT decision FROM review_moderation_events WHERE review_id=$1 ORDER BY review_version', [review.id])
        assert.deepEqual(audit.rows.map(row => row.decision), ['approved', 'rejected'])
      } finally { await reviewDb.end() }
      checkpoint('Reviews: moderation audit verified')
    })(), 180000, 'Verified review journey')

    await adminPage.goto('/admin', { waitUntil: 'domcontentloaded' })
    await operatorPage.locator('.admin-access').waitFor()
    await adminPage.locator('.admin-access').waitFor()
    const adminSession = await (await adminPage.request.get('/api/v1/auth/session', { headers })).json()
    const operatorSession = await (await operatorPage.request.get('/api/v1/auth/session', { headers })).json()
    const denizSession = await (await deniz.request.get('/api/v1/auth/session', { headers })).json()
    assert.equal(adminSession.role, 'Admin')
    assert.ok(adminSession.adminGrants?.some(grant => grant.capability === 'fulfillment.returns.read' &&
      grant.scopeType === 'global' && grant.scopeId === '*'), 'the bootstrap Admin has the exact global read grant')
    assert.equal(operatorSession.role, 'Admin')
    assert.ok(!operatorSession.adminGrants?.some(grant => grant.capability === 'fulfillment.returns.read'),
      'a regular Admin begins without the return queue grant')
    assert.equal(await operatorPage.locator('.admin-return-requests').count(), 0,
      'the Admin UI hides the queue when the global read grant is absent')
    const operatorDenied = await operatorPage.request.get('/api/v1/admin/return-requests', {
      headers: caseHeaders,
    })
    assert.equal(operatorDenied.status(), 403)
    await assertReturnAdminDenial(operatorDenied, operatorSession.id, 'admin', 'denied_role_or_grant', caseReference)
    returnQueueOperatorId = operatorSession.id
    const invalidScopeGrant = await adminPage.request.put(
      `/api/v1/admin/accounts/${returnQueueOperatorId}/grants`, {
        headers,
        data: { changes: [{ capability: 'fulfillment.returns.read', scopeType: 'seller',
          scopeId: 'deniz', granted: true, reason: 'Verify return review is global-only' }] },
      })
    assert.equal(invalidScopeGrant.status(), 400,
      'Identity rejects a seller-scoped grant for the global return queue capability')
    const grant = await adminPage.request.put(`/api/v1/admin/accounts/${returnQueueOperatorId}/grants`, {
      headers,
      data: { changes: [{ capability: 'fulfillment.returns.read', scopeType: 'global', scopeId: '*',
        granted: true, reason: 'Review synthetic returns in the local simulator' }] },
    })
    assert.equal(grant.status(), 204, 'only the separate global read capability is granted')
    returnQueueGrantGranted = true
    await operatorPage.reload({ waitUntil: 'domcontentloaded' })
    await operatorPage.locator('.admin-return-requests')
      .getByRole('heading', { name: 'Return request review queue', exact: true }).waitFor()
    const paymentNumberLikeCase = await operatorPage.request.get('/api/v1/admin/return-requests', {
      headers: { ...headers, 'X-Moda-Case-Reference': 'ORDER_4111_1111_1111_1111',
        'X-Moda-Reason-Code': 'synthetic_return_review' },
    })
    assert.equal(paymentNumberLikeCase.status(), 400)
    const invalidPaymentCaseAudit = await assertReturnAdminDenial(paymentNumberLikeCase,
      operatorSession.id, 'admin', 'invalid_case_context')
    assert.equal(invalidPaymentCaseAudit.case_reference, 'missing-case',
      'invalid payment-number-like return context is not written to the Fulfillment audit')
    const grantedOperatorSession = await (await operatorPage.request.get('/api/v1/auth/session', { headers })).json()
    assert.ok(grantedOperatorSession.adminGrants?.some(grant => grant.capability === 'fulfillment.returns.read' &&
      grant.scopeType === 'global' && grant.scopeId === '*'))
    assert.equal(await operatorPage.locator('.admin-return-requests').count(), 1,
      'the queue appears after the exact global grant is added')

    const anonymousResponse = await anonymousPage.request.get('/api/v1/admin/return-requests', {
      headers: caseHeaders,
    })
    assert.equal(anonymousResponse.status(), 401)
    assert.equal(await readReturnAdminAuditCount(anonymousResponse.headers()['x-correlation-id']), 0,
      'anonymous queue requests do not create Fulfillment audit rows')
    const customerDenied = await customer.request.get('/api/v1/admin/return-requests', { headers: caseHeaders })
    assert.equal(customerDenied.status(), 403)
    await assertReturnAdminDenial(customerDenied, customerSession.id, 'customer', 'denied_role_or_grant', caseReference)
    const fulfillmentKey = process.env.FULFILLMENT_KEY
    assert.ok(fulfillmentKey, 'FULFILLMENT_KEY is required for internal credential tests')
    const sellerDenied = await deniz.request.get('/api/v1/admin/return-requests', { headers: {
      ...caseHeaders,
      'X-Moda-Admin-Id': adminSession.id,
      'X-Moda-Admin-Actor-Type': 'admin',
      'X-Moda-Admin-Capability': 'fulfillment.returns.read',
      'X-Service-Key': fulfillmentKey,
      'X-Moda-Fulfillment-Admin-Key': fulfillmentKey,
    } })
    assert.equal(sellerDenied.status(), 403)
    await assertReturnAdminDenial(sellerDenied, denizSession.subjectId, 'seller', 'denied_role_or_grant', caseReference)
    const forgedInternalHeaders = {
      ...headers,
      'X-Service-Key': fulfillmentKey,
      'X-Moda-Admin-Id': adminSession.id,
      'X-Moda-Admin-Actor-Type': 'admin',
      'X-Moda-Admin-Capability': 'fulfillment.returns.read',
      'X-Moda-Case-Reference': caseReference,
      'X-Moda-Reason-Code': 'synthetic_return_review',
    }
    const internalPath = 'http://fulfillment:8080/internal/v1/admin/return-requests?limit=1'
    const missingAdminKey = await fetch(internalPath, { headers: forgedInternalHeaders })
    assert.equal(missingAdminKey.status, 401,
      'the shared Fulfillment key and forged Admin headers cannot read the internal queue')
    const sharedKeyAsAdminCredential = await fetch(internalPath, { headers: {
      ...forgedInternalHeaders, 'X-Moda-Fulfillment-Admin-Key': fulfillmentKey,
    } })
    assert.equal(sharedKeyAsAdminCredential.status, 401,
      'the shared Fulfillment key is rejected as the separate Admin credential')

    const invalidCase = await adminPage.request.get('/api/v1/admin/return-requests', {
      headers: { ...headers, 'X-Moda-Reason-Code': 'synthetic_return_review' },
    })
    assert.equal(invalidCase.status(), 400)
    await assertReturnAdminDenial(invalidCase, adminSession.id, 'admin', 'invalid_case_context')
    const invalidReason = await adminPage.request.get('/api/v1/admin/return-requests', {
      headers: { ...headers, 'X-Moda-Case-Reference': caseReference,
        'X-Moda-Reason-Code': 'customer@example.test payment 4111-1111-1111-1111' },
    })
    assert.equal(invalidReason.status(), 400)
    const invalidReasonAudit = await assertReturnAdminDenial(invalidReason, adminSession.id,
      'admin', 'invalid_reason_code', caseReference)
    assert.ok(!JSON.stringify(invalidReasonAudit).includes('customer@example.test'),
      'caller supplied reason text never enters the audit event')
    const invalidPagination = await adminPage.request.get('/api/v1/admin/return-requests?limit=51', {
      headers: caseHeaders,
    })
    assert.equal(invalidPagination.status(), 400)
    await assertReturnAdminDenial(invalidPagination, adminSession.id, 'admin', 'invalid_pagination', caseReference)
    const duplicatePagination = await adminPage.request.get('/api/v1/admin/return-requests?limit=1&limit=2', {
      headers: caseHeaders,
    })
    assert.equal(duplicatePagination.status(), 400)
    await assertReturnAdminDenial(duplicatePagination, adminSession.id,
      'admin', 'invalid_pagination', caseReference)
    const missingRequestMarker = await adminPage.request.get('/api/v1/admin/return-requests', {
      headers: { 'X-Moda-Case-Reference': caseReference, 'X-Moda-Reason-Code': 'synthetic_return_review' },
    })
    assert.equal(missingRequestMarker.status(), 403)
    await assertReturnAdminDenial(missingRequestMarker, adminSession.id,
      'admin', 'missing_request_marker', caseReference)

    const nonSyntheticReturnId = randomUUID()
    await fulfillmentDb.query(`
      INSERT INTO return_requests
        (id,order_id,customer_id,idempotency_key,payload_fingerprint,reason,status)
      VALUES ($1,$2,$3,$4,$5,$6,'requested')
    `, [nonSyntheticReturnId, accepted.orderId, customerSession.id, `non-synthetic-${randomUUID()}`,
      '0'.repeat(64), 'Legacy non-synthetic queue exclusion fixture'])
    const nonSyntheticItems = await fulfillmentDb.query(`
      INSERT INTO return_request_items
        (return_request_id,order_id,seller_order_id,seller_id,order_item_id,quantity)
      SELECT $1,order_id,seller_order_id,seller_id,order_item_id,quantity
      FROM return_request_items WHERE return_request_id=$2
    `, [nonSyntheticReturnId, returnRequest.returnRequestId])
    assert.equal(nonSyntheticItems.rowCount, 1)
    let hiddenNonSyntheticResponse
    try {
      hiddenNonSyntheticResponse = await adminPage.request.get('/api/v1/admin/return-requests?limit=50', {
        headers: caseHeaders,
      })
      assert.equal(hiddenNonSyntheticResponse.status(), 200)
      const hiddenPage = await hiddenNonSyntheticResponse.json()
      assert.ok(!hiddenPage.items.some(item => item.returnRequestId === nonSyntheticReturnId),
        'a legacy return request that defaults to non-synthetic is excluded from the queue')
    } finally {
      await fulfillmentDb.query('DELETE FROM return_request_items WHERE return_request_id=$1', [nonSyntheticReturnId])
      await fulfillmentDb.query('DELETE FROM return_requests WHERE id=$1', [nonSyntheticReturnId])
    }
    const hiddenAudit = await readReturnAdminAudit(hiddenNonSyntheticResponse.headers()['x-correlation-id'])
    assert.equal(hiddenAudit.outcome, 'succeeded')
    assert.ok(!JSON.stringify(hiddenAudit).includes(returnInput.reason))

    const firstPageResponse = await adminPage.request.get('/api/v1/admin/return-requests?limit=1', {
      headers: caseHeaders,
    })
    assert.equal(firstPageResponse.status(), 200)
    assert.equal(firstPageResponse.headers()['cache-control'], 'no-store')
    const firstPage = await firstPageResponse.json()
    assert.equal(firstPage.items.length, 1)
    assert.ok(firstPage.nextCursor, 'a bounded page returns a stable cursor when more synthetic returns exist')
    const secondPageResponse = await adminPage.request.get(
      '/api/v1/admin/return-requests?' + new URLSearchParams({ limit: '1', cursor: firstPage.nextCursor }), {
        headers: caseHeaders,
      })
    assert.equal(secondPageResponse.status(), 200)
    const secondPage = await secondPageResponse.json()
    assert.equal(secondPage.items.length, 1)
    const pagedRequests = [...firstPage.items, ...secondPage.items]
    assert.deepEqual(new Set(pagedRequests.map(item => item.returnRequestId)),
      new Set([returnRequest.returnRequestId, secondReturnRequest.returnRequestId]),
      'stable descending pagination includes both new return requests exactly once')
    for (const returnItem of pagedRequests) {
      assert.equal(returnItem.status, 'requested')
      const expectedSellerId = returnItem.returnRequestId === secondReturnRequest.returnRequestId ? 'kiyi' : 'deniz'
      assert.deepEqual(new Set(returnItem.items.map(item => item.sellerId)), new Set([expectedSellerId]),
        'each return request contains only its selected seller order items')
      assert.deepEqual(Object.keys(returnItem).sort(),
        ['createdAt', 'items', 'orderId', 'reason', 'returnRequestId', 'status'])
      for (const item of returnItem.items) {
        assert.deepEqual(Object.keys(item).sort(),
          ['orderItemId', 'quantity', 'sellerId', 'sellerName', 'sellerOrderId'])
      }
    }
    const safeProjection = JSON.stringify(pagedRequests)
    for (const forbidden of ['customerId', 'customerName', 'email', 'phone', 'address', 'payment', 'productName'])
      assert.equal(safeProjection.includes(forbidden), false, `the queue omits ${forbidden}`)
    const firstPageAudit = await readReturnAdminAudit(firstPageResponse.headers()['x-correlation-id'])
    const secondPageAudit = await readReturnAdminAudit(secondPageResponse.headers()['x-correlation-id'])
    assert.equal(firstPageAudit.outcome, 'succeeded')
    assert.equal(firstPageAudit.result_count, 1)
    assert.equal(secondPageAudit.result_count, 1)
    for (const audit of [firstPageAudit, secondPageAudit]) {
      assert.equal(audit.case_reference, caseReference)
      assert.ok(!JSON.stringify(audit).includes(returnInput.reason), 'customer reason text is not persisted in audit data')
      assert.ok(!JSON.stringify(audit).includes('customer@example.test'))
    }

    const operatorWorkspace = operatorPage.locator('.admin-return-requests')
    await operatorWorkspace.getByRole('heading', { name: 'Return request review queue', exact: true }).waitFor()
    const queueRoutePattern = '**/api/v1/admin/return-requests*'
    const emptyQueueRoute = async route => {
      const request = route.request()
      const url = new URL(request.url())
      const requestHeaders = request.headers()
      assert.equal(url.searchParams.get('limit'), '25')
      assert.equal(url.searchParams.has('cursor'), false, 'the initial page omits an empty cursor')
      assert.equal(requestHeaders['x-moda-request'], '1')
      assert.equal(requestHeaders['x-moda-case-reference'], caseReference)
      assert.equal(requestHeaders['x-moda-reason-code'], 'synthetic_return_review')
      await route.fulfill({ status: 200, contentType: 'application/json', headers: { 'Cache-Control': 'no-store' },
        body: JSON.stringify({ items: [], nextCursor: null, limit: 25 }) })
    }
    await operatorPage.route(queueRoutePattern, emptyQueueRoute)
    try {
      const caseReferenceInput = operatorWorkspace.getByLabel('Support case reference')
      await caseReferenceInput.fill('ORDER.4111.1111.1111.1111')
      assert.equal(await caseReferenceInput.evaluate(input => input.validity.valid), false,
        'the Admin return queue form blocks payment-number-like case references')
      await caseReferenceInput.fill(caseReference)
      const emptyResponsePromise = operatorPage.waitForResponse(response =>
        new URL(response.url()).pathname === '/api/v1/admin/return-requests' && response.request().method() === 'GET')
      await operatorWorkspace.getByRole('button', { name: 'Load return requests', exact: true }).click()
      const emptyResponse = await emptyResponsePromise
      assert.equal(emptyResponse.status(), 200)
      await operatorWorkspace.getByRole('status').filter({ hasText: 'No synthetic return requests are available.' }).waitFor()
    } finally {
      await operatorPage.unroute(queueRoutePattern, emptyQueueRoute)
    }

    let failureAttempts = 0
    const failedThenRecoveredRoute = async route => {
      failureAttempts++
      const requestHeaders = route.request().headers()
      assert.equal(requestHeaders['x-moda-request'], '1')
      assert.equal(requestHeaders['x-moda-case-reference'], caseReference)
      if (failureAttempts === 1) {
        await route.fulfill({ status: 503, contentType: 'application/problem+json', body: '{}' })
        return
      }
      await route.fulfill({ status: 200, contentType: 'application/json', headers: { 'Cache-Control': 'no-store' },
        body: JSON.stringify({ items: [], nextCursor: null, limit: 25 }) })
    }
    await operatorPage.route(queueRoutePattern, failedThenRecoveredRoute)
    try {
      const failedResponsePromise = operatorPage.waitForResponse(response =>
        new URL(response.url()).pathname === '/api/v1/admin/return-requests' && response.request().method() === 'GET')
      await operatorWorkspace.getByRole('button', { name: 'Load return requests', exact: true }).click()
      assert.equal((await failedResponsePromise).status(), 503)
      await operatorWorkspace.getByRole('alert')
        .filter({ hasText: 'Could not load return requests. Check the grant and case details, then try again.' }).waitFor()

      const recoveredResponsePromise = operatorPage.waitForResponse(response =>
        new URL(response.url()).pathname === '/api/v1/admin/return-requests' && response.request().method() === 'GET')
      await operatorWorkspace.getByRole('button', { name: 'Load return requests', exact: true }).click()
      assert.equal((await recoveredResponsePromise).status(), 200)
      await operatorWorkspace.getByRole('status')
        .filter({ hasText: 'No synthetic return requests are available.' }).waitFor()
      assert.equal(failureAttempts, 2, 'the queue can be retried after a service error')
    } finally {
      await operatorPage.unroute(queueRoutePattern, failedThenRecoveredRoute)
    }

    const olderFixture = {
      returnRequestId: randomUUID(),
      orderId: accepted.orderId,
      createdAt: new Date(Date.now() - 86_400_000).toISOString(),
      status: 'requested',
      reason: 'Synthetic older return page fixture',
      items: [{ orderItemId: kiyiLine.orderItemId, sellerOrderId: kiyiOrder.sellerOrderId,
        sellerId: 'kiyi', sellerName: 'Kıyı Studio', quantity: 1 }],
    }
    const pagedQueueRoute = async route => {
      const request = route.request()
      const url = new URL(request.url())
      const requestHeaders = request.headers()
      assert.equal(url.searchParams.get('limit'), '25')
      assert.equal(requestHeaders['x-moda-request'], '1')
      assert.equal(requestHeaders['x-moda-case-reference'], caseReference)
      assert.equal(requestHeaders['x-moda-reason-code'], 'synthetic_return_review')
      if (url.searchParams.has('cursor')) {
        assert.equal(url.searchParams.get('cursor'), 'ui-older-page-cursor')
        await new Promise(resolve => setTimeout(resolve, 200))
        await route.fulfill({ status: 200, contentType: 'application/json', headers: { 'Cache-Control': 'no-store' },
          body: JSON.stringify({ items: [olderFixture], nextCursor: null, limit: 25 }) })
        return
      }
      assert.equal(url.searchParams.has('cursor'), false)
      await route.fulfill({ status: 200, contentType: 'application/json', headers: { 'Cache-Control': 'no-store' },
        body: JSON.stringify({ items: pagedRequests, nextCursor: 'ui-older-page-cursor', limit: 25 }) })
    }
    await operatorPage.route(queueRoutePattern, pagedQueueRoute)
    try {
      const populatedResponsePromise = operatorPage.waitForResponse(response =>
        new URL(response.url()).pathname === '/api/v1/admin/return-requests' && response.request().method() === 'GET')
      await operatorWorkspace.getByRole('button', { name: 'Load return requests', exact: true }).click()
      const populatedResponse = await populatedResponsePromise
      assert.equal(populatedResponse.status(), 200)
      const populatedPage = await populatedResponse.json()
      assert.equal(populatedPage.items.length, 2)
      assert.ok(populatedPage.nextCursor)
      await operatorWorkspace.getByText(returnInput.reason, { exact: true }).waitFor()
      assert.equal(await operatorWorkspace.locator('script').count(), 0,
        'customer-supplied markup is rendered as escaped text')
      assert.equal(await operatorWorkspace.getByRole('button',
        { name: /approve|reject|refund|onayla|reddet|geri öde/i }).count(), 0,
      'the return review queue exposes no mutation controls')
      assert.equal(await operatorWorkspace.getByRole('button', { name: 'Load older requests', exact: true }).count(), 1,
        'the UI exposes an older-page action when the server returns a cursor')
      for (const width of [320, 768, 1440]) {
        await operatorPage.setViewportSize({ width, height: 900 })
        assert.ok(await operatorPage.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1),
          `Admin return queue fits ${width}px without horizontal scrolling`)
      }
      const olderPageResponsePromise = operatorPage.waitForResponse(response =>
        new URL(response.url()).pathname === '/api/v1/admin/return-requests' && response.request().method() === 'GET')
      await operatorWorkspace.getByRole('button', { name: 'Load older requests', exact: true }).click()
      await operatorWorkspace.getByText('Loading older requests…', { exact: true }).waitFor()
      const olderPageResponse = await olderPageResponsePromise
      assert.equal(olderPageResponse.status(), 200)
      assert.equal((await olderPageResponse.json()).nextCursor, null)
      await operatorWorkspace.getByText(olderFixture.reason, { exact: true }).waitFor()
      assert.equal(await operatorWorkspace.getByRole('button', { name: 'Load older requests', exact: true }).count(), 0,
        'the older-page action disappears at the end of the result set')
      await operatorPage.getByRole('button', { name: 'Türkçe', exact: true }).click()
      await operatorWorkspace.getByRole('heading', { name: 'İade talebi inceleme kuyruğu', exact: true }).waitFor()
      await operatorWorkspace.getByText('Talep edildi · yalnızca inceleme', { exact: true }).first().waitFor()
    } finally {
      await operatorPage.unroute(queueRoutePattern, pagedQueueRoute)
    }

    for (let index = 0; index < 2; index++) {
      const acceptedRead = await adminPage.request.get('/api/v1/admin/return-requests?limit=25', {
        headers: caseHeaders,
      })
      assert.equal(acceptedRead.status(), 200)
      const acceptedAudit = await readReturnAdminAudit(acceptedRead.headers()['x-correlation-id'])
      assert.equal(acceptedAudit.outcome, 'succeeded')
      assert.equal(acceptedAudit.actor_id, adminSession.id)
    }
    const rateLimited = await adminPage.request.get('/api/v1/admin/return-requests', { headers: caseHeaders })
    assert.equal(rateLimited.status(), 429,
      'the eleventh queue read is rate-limited by verified Admin account identity')
    assert.equal(await readReturnAdminAuditCount(rateLimited.headers()['x-correlation-id']), 0,
      'a rate-limited attempt does not create another Fulfillment audit write')
  } finally {
    if (returnQueueGrantGranted && returnQueueOperatorId) {
      const revoke = await adminPage.request.put(`/api/v1/admin/accounts/${returnQueueOperatorId}/grants`, {
        headers,
        data: { changes: [{ capability: 'fulfillment.returns.read', scopeType: 'global', scopeId: '*',
          granted: false, reason: 'Revoke temporary synthetic return review grant' }] },
      })
      assert.equal(revoke.status(), 204)
      returnQueueGrantGranted = false
    }
    await Promise.all([adminPage.close(), operatorPage.close(), anonymousPage.close()])
  }

  const returnSnapshotAfterReads = await readReturnSnapshot(accepted.orderId)
  assert.deepEqual(returnSnapshotAfterReads, returnSnapshotBeforeReads,
    'read-only Admin review leaves return request/item counts and statuses unchanged')
  await mkdir('/teststate', { recursive: true })
  await writeFile('/teststate/fulfillment-flow.json', JSON.stringify({
    orderId: accepted.orderId,
    paymentAttemptId: attempt.attemptId,
    customerEmail: `fulfillment-buyer-${runId}@example.test`,
    sellerOrderIds: { deniz: denizOrder.sellerOrderId, kiyi: kiyiOrder.sellerOrderId },
    trackingNumbers: { deniz: `SYN-${runId}`, kiyi: `KIYI-${runId}` },
    returnRequestId: returnRequest.returnRequestId,
    additionalReturnRequestId: secondReturnRequest.returnRequestId,
    returnItemOrderItemId: denizLine.orderItemId,
    returnItemQuantity: returnRequest.items[0].quantity,
    returnItemOrderedQuantity: denizLine.quantity,
    returnSellerOrderId: denizOrder.sellerOrderId,
    returnSellerId: denizOrder.sellerId,
  }, null, 2), 'utf8')
  console.log('Verified customer-visible multi-boutique delivery totals, UI return request without refund, captured payment invariance, synthetic provenance, read-only case-audited return queue, authorization, privacy, pagination, XSS-safe rendering and responsive views:', slug)
} catch (error) {
  const detail = String(error instanceof Error ? error.stack ?? error.message : error)
    .split('\n').slice(0, 5).join(' | ').slice(0, 1200)
  const annotation = detail.replace(/%/g, '%25').replace(/\r/g, '%0D')
    .replace(/\n/g, '%0A').replace(/:/g, '%3A').replace(/,/g, '%2C')
  console.log(`::error title=Fulfillment journey failed::${annotation}`)
  throw error
} finally {
  if (fulfillmentDbConnected) await fulfillmentDb.end()
  if (checkoutDbConnected) await checkoutDb.end()
  if (paymentsDbConnected) await paymentsDb.end()
  await browser.close()
}
