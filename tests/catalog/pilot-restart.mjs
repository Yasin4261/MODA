import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import { request as playwrightRequest } from 'playwright'
import { signInApi } from './mfa.mjs'

const baseURL = 'http://storefront'
const headers = { 'X-Moda-Request': '1' }
const customerPassword = process.env.MODA_FULFILLMENT_CUSTOMER_PASSWORD || 'Local-fulfillment-customer-1!'
const state = JSON.parse(await readFile('/teststate/pilot-restart.json', 'utf8'))
const { fulfillment, settlement } = state

assert.ok(fulfillment?.orderId, 'pilot-restart.json includes the synthetic two-boutique order')
assert.ok(fulfillment?.returnRequestId, 'pilot-restart.json includes the return request')
assert.ok(fulfillment?.customerEmail, 'pilot-restart.json includes the synthetic customer email')
assert.ok(fulfillment?.sellerOrderIds?.deniz && fulfillment?.sellerOrderIds?.kiyi,
  'pilot-restart.json includes both seller order IDs')
assert.equal(fulfillment.trackingNumbers?.length, 2,
  'pilot-restart.json includes both boutique tracking numbers')
assert.ok(fulfillment?.returnItemOrderItemId, 'pilot-restart.json includes the returned order item ID')
assert.ok(settlement?.startDate && settlement?.endDate && settlement?.report?.runId,
  'pilot-restart.json includes the settlement window and saved report snapshot')

let customer
let admin

try {
  customer = await playwrightRequest.newContext({ baseURL })
  admin = await playwrightRequest.newContext({ baseURL })

  await signInApi(customer, fulfillment.customerEmail, customerPassword, headers)
  await signInApi(admin, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local', headers)

  const customerSessionResponse = await customer.get('/api/v1/auth/session', { headers })
  assert.equal(customerSessionResponse.status(), 200)
  assert.equal((await customerSessionResponse.json()).role, 'Customer')

  const orderResponse = await customer.get(`/api/v1/orders/${fulfillment.orderId}`, { headers })
  assert.equal(orderResponse.status(), 200, 'Checkout serves the order after Checkout restarts')
  const order = await orderResponse.json()
  assert.equal(order.status, 'confirmed')
  assert.deepEqual(
    order.sellerOrders.map(sellerOrder => sellerOrder.sellerOrderId).sort(),
    [fulfillment.sellerOrderIds.deniz, fulfillment.sellerOrderIds.kiyi].sort(),
    'the recovered order still contains both boutique orders',
  )

  const shipmentResponse = await customer.get(`/api/v1/orders/${fulfillment.orderId}/shipments`, { headers })
  assert.equal(shipmentResponse.status(), 200, 'Fulfillment serves shipment records after Fulfillment restarts')
  const shipments = (await shipmentResponse.json()).shipments
  assert.equal(shipments.length, 2)
  assert.deepEqual(
    shipments.map(shipment => shipment.trackingNumber).sort(),
    fulfillment.trackingNumbers.slice().sort(),
    'both boutique tracking numbers survive the service restart',
  )
  assert.ok(shipments.every(shipment => shipment.status === 'delivered'),
    'both recovered boutique shipments remain delivered')
  assert.deepEqual(
    shipments.map(shipment => shipment.sellerId).sort(),
    ['deniz', 'kiyi'],
    'the recovered tracking entries remain partitioned by boutique',
  )

  const returnsResponse = await customer.get(`/api/v1/orders/${fulfillment.orderId}/returns`, { headers })
  assert.equal(returnsResponse.status(), 200, 'Fulfillment serves customer return records after restart')
  const requests = (await returnsResponse.json()).requests
  const returnRequest = requests.find(request => request.returnRequestId === fulfillment.returnRequestId)
  assert.ok(returnRequest, 'the original return request is still present after restart')
  assert.equal(returnRequest.status, 'requested', 'recovery does not approve or reject the request')
  assert.ok(returnRequest.items.some(item => item.orderItemId === fulfillment.returnItemOrderItemId),
    'the recovered request still references the originally returned order line')
  if (fulfillment.additionalReturnRequestId) {
    const additionalReturn = requests.find(request =>
      request.returnRequestId === fulfillment.additionalReturnRequestId)
    assert.ok(additionalReturn, 'the second synthetic return request is still present after restart')
    assert.equal(additionalReturn.status, 'requested')
  }

  const adminSessionResponse = await admin.get('/api/v1/auth/session', { headers })
  assert.equal(adminSessionResponse.status(), 200)
  const adminSession = await adminSessionResponse.json()
  assert.equal(adminSession.role, 'Admin')
  assert.ok(adminSession.adminGrants?.some(grant => grant.capability === 'payments.settlements.simulate' &&
    grant.scopeType === 'global' && grant.scopeId === '*'),
  'the Bootstrap Admin has the global capability needed to read the saved report')

  const reportResponse = await admin.get(
    `/api/v1/admin/settlement-simulation/runs/${settlement.startDate}/${settlement.endDate}`, { headers },
  )
  assert.equal(reportResponse.status(), 200, 'Payments serves the saved report after Payments restarts')
  const report = await reportResponse.json()
  assert.deepEqual(report, settlement.report,
    'the recovered weekly settlement report exactly matches its saved immutable snapshot')
  const reportOrder = report.orders.find(item => item.orderId === fulfillment.orderId)
  assert.ok(reportOrder, 'the report includes the same recovered two-boutique order')
  assert.equal(reportOrder.returnReviewRequired, true,
    'the report keeps the same order flagged for its requested return')
  assert.deepEqual(new Set(report.sellers.map(seller => seller.sellerId)), new Set(['deniz', 'kiyi']),
    'the saved report retains seller aggregates for both boutiques')
  assert.equal(report.moneyTransferExecuted, false, 'the weekly report remains simulation-only after recovery')

  console.log('Verified the synthetic multi-boutique order, tracking, requested return and settlement snapshot after service restarts:', fulfillment.orderId)
} finally {
  await Promise.all([customer, admin].filter(Boolean).map(context => context.dispose()))
}
