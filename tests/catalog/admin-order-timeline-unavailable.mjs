import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import { request as playwrightRequest } from 'playwright'
import pg from 'pg'
import { signInApi } from './mfa.mjs'

const baseURL = 'http://storefront'
const marker = { 'X-Moda-Request': '1' }
const state = JSON.parse(await readFile('/teststate/pilot-restart.json', 'utf8'))
const { fulfillment } = state
assert.ok(fulfillment?.timelineOperatorId && fulfillment?.timelineCaseReference && fulfillment?.orderId,
  'the timeline journey saved its authorized operator, case reference, and order ID')

const operator = await playwrightRequest.newContext({ baseURL })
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

try {
  await Promise.all([checkoutDb.connect(), paymentsDb.connect()])
  await signInApi(operator, 'operator', process.env.MODA_OPERATOR_PASSWORD || 'operator-local', marker)
  const session = await (await operator.get('/api/v1/auth/session', { headers: marker })).json()
  assert.equal(session.id, fulfillment.timelineOperatorId)
  const response = await operator.get(`/api/v1/admin/orders/${fulfillment.orderId}/timeline`, {
    headers: {
      ...marker,
      'X-Moda-Case-Reference': fulfillment.timelineCaseReference,
      'X-Moda-Reason-Code': 'synthetic_order_timeline_review',
    },
  })
  assert.equal(response.status(), 503,
    'when Fulfillment is unavailable after Checkout succeeds, the gateway fails closed')
  assert.match(response.headers()['content-type'] || '', /application\/problem\+json/)
  const body = await response.json()
  for (const field of ['orderId', 'statusEvents', 'payments', 'fulfillment', 'shipments', 'returns'])
    assert.equal(Object.hasOwn(body, field), false, `503 response contains no partial ${field} payload`)

  const audit = await checkoutDb.query(`SELECT actor_id,case_reference,reason_code,outcome
    FROM checkout_admin_order_timeline_audit_events WHERE correlation_id=$1`,
  [response.headers()['x-correlation-id']])
  assert.equal(audit.rowCount, 1, 'Checkout records its completed source read before the fanout')
  assert.deepEqual(audit.rows[0], {
    actor_id: session.id,
    case_reference: fulfillment.timelineCaseReference,
    reason_code: 'synthetic_order_timeline_review',
    outcome: 'succeeded',
  })
  const paymentAudit = await paymentsDb.query(`SELECT actor_id,case_reference,reason_code,outcome
    FROM payments_admin_order_timeline_audit_events WHERE correlation_id=$1`,
  [response.headers()['x-correlation-id']])
  assert.equal(paymentAudit.rowCount, 1, 'the available Payments source completes and records its read audit')
  assert.deepEqual(paymentAudit.rows[0], {
    actor_id: session.id,
    case_reference: fulfillment.timelineCaseReference,
    reason_code: 'synthetic_order_timeline_review',
    outcome: 'succeeded',
  })
  console.log('Verified fail-closed timeline response with Fulfillment unavailable after Checkout preflight.')
} finally {
  await checkoutDb.end().catch(() => {})
  await paymentsDb.end().catch(() => {})
  await operator.dispose()
}
