import assert from 'node:assert/strict'
import { randomUUID } from 'node:crypto'
import { chromium } from 'playwright'
import pg from 'pg'
import { signInPage } from './mfa.mjs'

const baseURL = 'http://storefront'
const slug = process.env.MODA_TEST_SLUG
assert.ok(slug && /^[a-z0-9-]+$/.test(slug), 'Set MODA_TEST_SLUG to the product and two-offer fixture from journey.mjs')
const runId = slug + '-fulfillment-' + Date.now().toString(36) + '-' + randomUUID().slice(0, 8)
const headers = { 'X-Moda-Request': '1' }
const customerPassword = 'Local-fulfillment-customer-1!'
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })
let fulfillmentDbConnected = false
const fulfillmentDb = new pg.Client({
  host: process.env.FULFILLMENT_TEST_DB_HOST || 'fulfillment-db',
  port: Number(process.env.FULFILLMENT_TEST_DB_PORT || 5432),
  database: process.env.FULFILLMENT_TEST_DB_NAME || 'fulfillment',
  user: process.env.FULFILLMENT_TEST_DB_USER || 'fulfillment',
  password: process.env.FULFILLMENT_TEST_DB_PASSWORD || 'fulfillment-local',
  connectionTimeoutMillis: 5000,
})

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
  await page.goto('/sign-in')
  await page.getByRole('button', { name: 'English', exact: true }).click()
  await page.getByRole('link', { name: 'Create a customer account', exact: true }).click()
  await page.getByLabel('Display name').fill('Fulfillment Fixture ' + label)
  await page.getByLabel('Email', { exact: true }).fill(email)
  await page.getByLabel('New password').fill(customerPassword)
  await page.getByRole('button', { name: 'Create account', exact: true }).click()
  await page.getByText('Check your email to verify your account.').waitFor()
  await followMailpitLink(page, email, '/verify-email')
  await page.getByRole('button', { name: 'Verify email', exact: true }).click()
  await page.getByText('Email verified. You can now sign in.').waitFor()
  await signInPage(page, email, customerPassword)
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
  await page.goto('/sign-in')
  await page.getByRole('button', { name: 'English', exact: true }).click()
  await signInPage(page, account, process.env[account === 'deniz' ? 'MODA_DENIZ_PASSWORD' : 'MODA_KIYI_PASSWORD'] || `${account}-local`)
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

try {
  const customer = await createCustomer('buyer')
  const otherCustomer = await createCustomer('other-buyer')
  const deliveryAddress = await createDeliveryAddress(customer, 'buyer')
  const otherAddress = await createDeliveryAddress(otherCustomer, 'other')
  const crossOwnerAddress = await otherCustomer.request.get('/api/v1/customer/addresses', { headers })
  assert.equal(crossOwnerAddress.status(), 200)
  assert.equal((await crossOwnerAddress.json()).items.some(address => address.id === deliveryAddress.id), false,
    'a customer cannot list another customer\'s saved address')
  const customerSession = await (await customer.request.get('/api/v1/auth/session', { headers })).json()
  const deniz = await signInSeller('deniz')
  const kiyi = await signInSeller('kiyi')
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
    headers,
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

  const shipmentInput = {
    carrier: 'Synthetic Carrier',
    trackingNumber: `SYN-${runId}`,
    items: [{ orderItemId: denizLine.orderItemId, quantity: 1 }],
  }
  const shipmentUrl = `/api/v1/seller/orders/${accepted.orderId}/${denizOrder.sellerOrderId}/shipments`
  const shipmentKey = randomUUID()
  const shipmentResponse = await deniz.request.post(shipmentUrl, {
    headers: { ...headers, 'Idempotency-Key': shipmentKey }, data: shipmentInput,
  })
  assert.equal(shipmentResponse.status(), 200)
  const shipmentAuditCorrelation = shipmentResponse.headers()['x-correlation-id']
  assert.match(shipmentAuditCorrelation || '', /^[0-9a-f]{32}$/, 'the gateway returns its persisted shipment correlation ID')
  const shipment = await shipmentResponse.json()
  assert.equal(shipment.status, 'in_transit')
  assert.equal(shipment.items[0].quantity, 1, 'the seller can ship part of its two-piece line')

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

  const kiyiShipmentInput = {
    carrier: 'Synthetic Carrier',
    trackingNumber: `KIYI-${runId}`,
    items: [{ orderItemId: kiyiLine.orderItemId, quantity: 1 }],
  }
  const kiyiShipmentResponse = await kiyi.request.post(
    `/api/v1/seller/orders/${accepted.orderId}/${kiyiOrder.sellerOrderId}/shipments`, {
      headers: { ...headers, 'Idempotency-Key': randomUUID() }, data: kiyiShipmentInput,
    },
  )
  assert.equal(kiyiShipmentResponse.status(), 200,
    'the second boutique can create its own shipment after the first boutique')
  const kiyiShipment = await kiyiShipmentResponse.json()
  const crossSellerShipmentRead = await deniz.request.get(
    `/api/v1/seller/orders/${accepted.orderId}/${kiyiOrder.sellerOrderId}/shipments`, { headers },
  )
  assert.equal(crossSellerShipmentRead.status(), 404,
    'one seller cannot read another boutique\'s shipment history')
  const kiyiDeliveredResponse = await kiyi.request.post(
    `/api/v1/seller/orders/${accepted.orderId}/${kiyiOrder.sellerOrderId}/shipments/${kiyiShipment.shipmentId}/delivered`,
    { headers },
  )
  assert.equal(kiyiDeliveredResponse.status(), 200)
  assert.equal((await kiyiDeliveredResponse.json()).status, 'delivered')

  const replayResponse = await deniz.request.post(shipmentUrl, {
    headers: { ...headers, 'Idempotency-Key': shipmentKey }, data: shipmentInput,
  })
  assert.equal(replayResponse.status(), 200)
  assert.equal((await replayResponse.json()).shipmentId, shipment.shipmentId, 'same key and payload returns the same shipment')
  const reusedKey = await deniz.request.post(shipmentUrl, {
    headers: { ...headers, 'Idempotency-Key': shipmentKey },
    data: { ...shipmentInput, trackingNumber: `CHANGED-${runId}` },
  })
  assert.equal(reusedKey.status(), 409, 'same key with a changed payload conflicts')

  const deliveredResponse = await deniz.request.post(
    `/api/v1/seller/orders/${accepted.orderId}/${denizOrder.sellerOrderId}/shipments/${shipment.shipmentId}/delivered`,
    { headers },
  )
  assert.equal(deliveredResponse.status(), 200, 'the synthetic seller can record carrier delivery confirmation')
  assert.equal((await deliveredResponse.json()).status, 'delivered')

  const customerShipmentsResponse = await customer.request.get(`/api/v1/orders/${accepted.orderId}/shipments`, { headers })
  assert.equal(customerShipmentsResponse.status(), 200)
  const customerShipments = await customerShipmentsResponse.json()
  assert.equal(customerShipments.shipments.length, 2)
  assert.deepEqual(customerShipments.shipments.map(item => item.sellerId).sort(), ['deniz', 'kiyi'])
  assert.ok(customerShipments.shipments.every(item => item.status === 'delivered'))
  await customer.goto(`/orders/${accepted.orderId}`)
  await customer.getByRole('heading', { name: 'Boutique shipping and tracking' }).waitFor()
  await customer.getByText(`SYN-${runId}`).waitFor()
  await customer.getByRole('heading', { name: 'Request a return' }).waitFor()
  for (const width of [320, 768, 1440]) {
    await customer.setViewportSize({ width, height: 900 })
    const overflow = await readHorizontalOverflow(customer)
    assert.equal(overflow.hasOverflow, false,
      `customer tracking and returns fit at ${width}px; ${JSON.stringify(overflow)}`)
  }

  await deniz.goto('/seller')
  await deniz.getByRole('button', { name: 'Orders and shipping' }).click()
  await deniz.getByRole('heading', { name: 'Orders and shipping' }).waitFor()
  await deniz.getByText(`SYN-${runId}`).waitFor()
  for (const width of [320, 768, 1440]) {
    await deniz.setViewportSize({ width, height: 900 })
    const overflow = await deniz.evaluate(() => document.documentElement.scrollWidth > window.innerWidth)
    assert.equal(overflow, false, `seller order operations fit at ${width}px`)
  }

  const otherCustomerView = await otherCustomer.request.get(`/api/v1/orders/${accepted.orderId}/shipments`, { headers })
  assert.equal(otherCustomerView.status(), 404, 'another customer cannot view this order shipment')

  const returnInput = { reason: 'Synthetic partial return', items: [{ orderItemId: denizLine.orderItemId, quantity: 1 }] }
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

  await fulfillmentDb.connect()
  fulfillmentDbConnected = true
  try {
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
      correlationId: returnAuditCorrelation,
      action: 'return-requested',
      actorType: 'customer',
      actorId: customerSession.id,
      orderId: accepted.orderId,
      resourceId: returnRequest.returnRequestId,
    })
  } finally {
    await fulfillmentDb.end()
    fulfillmentDbConnected = false
  }

  console.log('Verified confirmed two-seller fulfillment, partial shipment, ownership, idempotency, customer view, request-only partial return and persisted audit events:', slug)
} catch (error) {
  const detail = String(error instanceof Error ? error.stack ?? error.message : error)
    .split('\n').slice(0, 5).join(' | ').slice(0, 1200)
  const annotation = detail.replace(/%/g, '%25').replace(/\r/g, '%0D')
    .replace(/\n/g, '%0A').replace(/:/g, '%3A').replace(/,/g, '%2C')
  console.log(`::error title=Fulfillment journey failed::${annotation}`)
  throw error
} finally {
  if (fulfillmentDbConnected) await fulfillmentDb.end()
  await browser.close()
}
