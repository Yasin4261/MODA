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
assert.deepEqual(Object.keys(fulfillment.trackingNumbers ?? {}).sort(), ['deniz', 'kiyi'],
  'pilot-restart.json includes the tracking number for each boutique')
assert.ok(fulfillment?.returnItemOrderItemId, 'pilot-restart.json includes the returned order item ID')
assert.ok(fulfillment?.returnSellerOrderId && fulfillment?.returnSellerId,
  'pilot-restart.json includes the boutique that owns the returned line')
assert.ok(fulfillment?.returnItemQuantity > 0 && fulfillment?.returnItemOrderedQuantity > fulfillment.returnItemQuantity,
  'pilot-restart.json describes a genuinely partial return of the delivered line')
assert.ok(settlement?.startDate && settlement?.endDate && settlement?.report?.runId,
  'pilot-restart.json includes the settlement window and saved report snapshot')

let customer
let admin
let operator
let timelineGrantRevoked = false

try {
  customer = await playwrightRequest.newContext({ baseURL })
  admin = await playwrightRequest.newContext({ baseURL })
  operator = await playwrightRequest.newContext({ baseURL })

  await signInApi(customer, fulfillment.customerEmail, customerPassword, headers)
  await signInApi(admin, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local', headers)
  await signInApi(operator, 'operator', process.env.MODA_OPERATOR_PASSWORD || 'operator-local', headers)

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
  assert.ok(shipments.every(shipment => shipment.status === 'delivered'),
    'both recovered boutique shipments remain delivered')
  assert.deepEqual(
    shipments.map(({ sellerId, sellerOrderId, trackingNumber }) => ({ sellerId, sellerOrderId, trackingNumber }))
      .sort((first, second) => first.sellerId.localeCompare(second.sellerId)),
    [
      { sellerId: 'deniz', sellerOrderId: fulfillment.sellerOrderIds.deniz,
        trackingNumber: fulfillment.trackingNumbers.deniz },
      { sellerId: 'kiyi', sellerOrderId: fulfillment.sellerOrderIds.kiyi,
        trackingNumber: fulfillment.trackingNumbers.kiyi },
    ],
    'each boutique keeps its own seller order and tracking number after restart',
  )

  const returnsResponse = await customer.get(`/api/v1/orders/${fulfillment.orderId}/returns`, { headers })
  assert.equal(returnsResponse.status(), 200, 'Fulfillment serves customer return records after restart')
  const requests = (await returnsResponse.json()).requests
  const returnRequest = requests.find(request => request.returnRequestId === fulfillment.returnRequestId)
  assert.ok(returnRequest, 'the original return request is still present after restart')
  assert.equal(returnRequest.status, 'requested', 'recovery does not approve or reject the request')
  assert.ok(returnRequest.items.some(item => item.orderItemId === fulfillment.returnItemOrderItemId),
    'the recovered request still references the originally returned order line')
  assert.deepEqual(returnRequest.items.map(({ orderItemId, quantity, sellerId, sellerOrderId }) => ({
    orderItemId, quantity, sellerId, sellerOrderId,
  })), [{
    orderItemId: fulfillment.returnItemOrderItemId,
    quantity: fulfillment.returnItemQuantity,
    sellerId: fulfillment.returnSellerId,
    sellerOrderId: fulfillment.returnSellerOrderId,
  }], 'the exact single partial line remains requested after restart')
  assert.ok(fulfillment.returnItemQuantity < fulfillment.returnItemOrderedQuantity,
    'the requested quantity remains less than the delivered line quantity')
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

  assert.ok(fulfillment.timelineSnapshot && fulfillment.timelineOperatorId && fulfillment.timelineCaseReference,
    'pilot-restart.json includes the saved Admin timeline and temporary operator grant')
  const operatorSessionResponse = await operator.get('/api/v1/auth/session', { headers })
  assert.equal(operatorSessionResponse.status(), 200)
  const operatorSession = await operatorSessionResponse.json()
  assert.equal(operatorSession.id, fulfillment.timelineOperatorId)
  assert.ok(operatorSession.adminGrants?.some(grant => grant.capability === 'orders.timeline.read' &&
    grant.scopeType === 'global' && grant.scopeId === '*'),
  'the same operator keeps its exact global timeline grant across API restart')
  const timelineResponse = await operator.get(`/api/v1/admin/orders/${fulfillment.orderId}/timeline`, {
    headers: { ...headers, 'X-Moda-Case-Reference': fulfillment.timelineCaseReference,
      'X-Moda-Reason-Code': 'synthetic_order_timeline_review' },
  })
  assert.equal(timelineResponse.status(), 200, 'the Admin timeline is available after service restart')
  assert.deepEqual(await timelineResponse.json(), fulfillment.timelineSnapshot,
    'Checkout, Payments, and Fulfillment return the exact same read-only timeline after restart')
  const revokeTimelineGrant = await admin.put(
    `/api/v1/admin/accounts/${fulfillment.timelineOperatorId}/grants`, {
      headers,
      data: { changes: [{ capability: 'orders.timeline.read', scopeType: 'global', scopeId: '*',
        granted: false, reason: 'Revoke the temporary synthetic timeline review grant after restart proof' }] },
    })
  assert.equal(revokeTimelineGrant.status(), 204)
  timelineGrantRevoked = true
  const revokedOperatorSession = await (await operator.get('/api/v1/auth/session', { headers })).json()
  assert.ok(!revokedOperatorSession.adminGrants?.some(grant => grant.capability === 'orders.timeline.read'),
    'the temporary timeline grant is revoked after restart verification')

  const attemptResponse = await fetch(`http://payments:8080/internal/v1/attempts/${fulfillment.paymentAttemptId}`, {
    headers: { 'X-Service-Key': process.env.PAYMENTS_KEY, 'X-Moda-Request': '1' },
  })
  assert.equal(attemptResponse.status, 200, 'Payments retains the same order attempt after its restart')
  const attempt = await attemptResponse.json()
  assert.equal(attempt.status, 'captured')
  assert.equal(attempt.orderId, fulfillment.orderId)
  assert.deepEqual(new Set(attempt.sellerSplits.map(split => split.sellerOrderId)),
    new Set(Object.values(fulfillment.sellerOrderIds)),
    'the recovered payment attempt still contains both boutique allocations')

  console.log('Verified the synthetic multi-boutique order, tracking, requested return and settlement snapshot after service restarts:', fulfillment.orderId)
} finally {
  if (!timelineGrantRevoked && admin && fulfillment.timelineOperatorId) {
    await admin.put(`/api/v1/admin/accounts/${fulfillment.timelineOperatorId}/grants`, {
      headers,
      data: { changes: [{ capability: 'orders.timeline.read', scopeType: 'global', scopeId: '*',
        granted: false, reason: 'Clean up the temporary synthetic timeline review grant' }] },
    }).catch(() => {})
  }
  await Promise.all([customer, admin, operator].filter(Boolean).map(context => context.dispose()))
}
