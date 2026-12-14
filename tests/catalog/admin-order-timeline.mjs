import assert from 'node:assert/strict'
import { randomUUID } from 'node:crypto'
import { readFile, writeFile } from 'node:fs/promises'
import { chromium, request as playwrightRequest } from 'playwright'
import pg from 'pg'
import { signInApi, signInPage } from './mfa.mjs'

const baseURL = 'http://storefront'
const marker = { 'X-Moda-Request': '1' }
const runId = `order-timeline-${Date.now().toString(36)}-${randomUUID().slice(0, 8)}`
const caseReference = `CASE-${runId}`
const reasonCode = 'synthetic_order_timeline_review'
const allowedReasons = new Set([
  reasonCode, 'invalid_case_context', 'invalid_reason_code', 'missing_request_marker',
  'denied_role_or_grant', 'missing_verified_order_provenance', 'not_found',
])
const state = JSON.parse(await readFile('/teststate/pilot-restart.json', 'utf8'))
const { fulfillment } = state
assert.ok(fulfillment?.orderId && fulfillment?.paymentAttemptId,
  'pilot-restart.json contains the synthetic two-boutique order')
assert.ok(fulfillment.timelineSnapshot === undefined, 'the timeline baseline is written only after the first read')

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
const fulfillmentDb = new pg.Client({
  host: process.env.FULFILLMENT_TEST_DB_HOST || 'fulfillment-db',
  port: Number(process.env.FULFILLMENT_TEST_DB_PORT || 5432),
  database: process.env.FULFILLMENT_TEST_DB_NAME || 'fulfillment',
  user: process.env.FULFILLMENT_TEST_DB_USER || 'fulfillment',
  password: process.env.FULFILLMENT_TEST_DB_PASSWORD || 'fulfillment-local',
  connectionTimeoutMillis: 5000,
})

const admin = await playwrightRequest.newContext({ baseURL })
const operator = await playwrightRequest.newContext({ baseURL })
const customer = await playwrightRequest.newContext({ baseURL })
const seller = await playwrightRequest.newContext({ baseURL })
const anonymous = await playwrightRequest.newContext({ baseURL })
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })
let operatorId
let nonSyntheticOrder

function safeHeaders(caseValue = caseReference, reason = reasonCode) {
  return { ...marker, 'X-Moda-Case-Reference': caseValue, 'X-Moda-Reason-Code': reason }
}

async function assertConstraintViolationInSavepoint(db, query, values, message) {
  const savepoint = 'expected_constraint_violation'
  await db.query('SAVEPOINT ' + savepoint)
  try {
    await assert.rejects(db.query(query, values), error => error.code === '23514', message)
  } finally {
    await db.query('ROLLBACK TO SAVEPOINT ' + savepoint)
    await db.query('RELEASE SAVEPOINT ' + savepoint)
  }
}

async function verifyCheckoutTimelineMigration() {
  const schema = `checkout_timeline_${randomUUID().replaceAll('-', '')}`
  const migration = await readFile(new URL('./005_admin_order_timeline.sql', import.meta.url), 'utf8')
  const syntheticId = randomUUID()
  const ordinaryId = randomUUID()
  await checkoutDb.query('BEGIN')
  try {
    await checkoutDb.query(`CREATE SCHEMA ${schema}`)
    await checkoutDb.query(`SET LOCAL search_path TO ${schema}`)
    await checkoutDb.query(`CREATE TABLE checkout_orders (
      id uuid PRIMARY KEY, status text NOT NULL, is_synthetic boolean NOT NULL
    )`)
    await checkoutDb.query('INSERT INTO checkout_orders (id,status,is_synthetic) VALUES ($1,$2,true),($3,$4,false)',
      [syntheticId, 'confirmed', ordinaryId, 'awaiting_payment'])
    await checkoutDb.query(migration)
    const before = await checkoutDb.query(`SELECT order_id::text,status,previous_status,is_baseline
      FROM checkout_order_status_events ORDER BY order_id`)
    assert.deepEqual(before.rows, [{
      order_id: syntheticId, status: 'confirmed', previous_status: null, is_baseline: true,
    }], 'legacy synthetic orders start with an explicit current-state baseline; unavailable past transitions are not invented')
    await checkoutDb.query('UPDATE checkout_orders SET status=$2 WHERE id=$1', [syntheticId, 'expired'])
    const after = await checkoutDb.query(`SELECT status,previous_status,is_baseline
      FROM checkout_order_status_events WHERE order_id=$1 ORDER BY occurred_at,id`, [syntheticId])
    assert.deepEqual(after.rows, [
      { status: 'confirmed', previous_status: null, is_baseline: true },
      { status: 'expired', previous_status: 'confirmed', is_baseline: false },
    ], 'future transitions append after the migration-time baseline')
    await assertConstraintViolationInSavepoint(checkoutDb,
      'UPDATE checkout_order_status_events SET status=$2 WHERE order_id=$1', [syntheticId, 'confirmed'],
      'Checkout timeline events are append-only')
  } finally {
    await checkoutDb.query('ROLLBACK')
  }
}

async function verifyFulfillmentTimelineMigration() {
  const schema = `fulfillment_timeline_${randomUUID().replaceAll('-', '')}`
  const migration = await readFile(new URL('./003_admin_order_timeline.sql', import.meta.url), 'utf8')
  const evidencedOrder = randomUUID()
  const unknownOriginOrder = randomUUID()
  const shipmentOnlyOrder = randomUUID()
  await fulfillmentDb.query('BEGIN')
  try {
    await fulfillmentDb.query(`CREATE SCHEMA ${schema}`)
    await fulfillmentDb.query(`SET LOCAL search_path TO ${schema}`)
    await fulfillmentDb.query(`CREATE TABLE fulfillment_orders (
      order_id uuid PRIMARY KEY, customer_id text NOT NULL, source_status text NOT NULL,
      first_seen_at timestamptz NOT NULL DEFAULT clock_timestamp()
    )`)
    await fulfillmentDb.query(`CREATE TABLE return_requests (
      id uuid PRIMARY KEY, order_id uuid NOT NULL, is_synthetic boolean NOT NULL
    )`)
    await fulfillmentDb.query('CREATE TABLE shipments (id uuid PRIMARY KEY,order_id uuid NOT NULL)')
    await fulfillmentDb.query(`INSERT INTO fulfillment_orders (order_id,customer_id,source_status)
      VALUES ($1,'synthetic-test-customer','confirmed'),($2,'old-customer','confirmed'),($3,'old-customer','confirmed')`,
    [evidencedOrder, unknownOriginOrder, shipmentOnlyOrder])
    await fulfillmentDb.query('INSERT INTO return_requests (id,order_id,is_synthetic) VALUES ($1,$2,true)',
      [randomUUID(), evidencedOrder])
    await fulfillmentDb.query('INSERT INTO return_requests (id,order_id,is_synthetic) VALUES ($1,$2,false)',
      [randomUUID(), unknownOriginOrder])
    await fulfillmentDb.query('INSERT INTO shipments (id,order_id) VALUES ($1,$2)',
      [randomUUID(), shipmentOnlyOrder])
    await fulfillmentDb.query(migration)
    const provenance = await fulfillmentDb.query(
      'SELECT order_id::text,is_synthetic FROM fulfillment_orders ORDER BY order_id')
    assert.deepEqual(provenance.rows, [
      { order_id: evidencedOrder, is_synthetic: true },
      { order_id: unknownOriginOrder, is_synthetic: null },
      { order_id: shipmentOnlyOrder, is_synthetic: null },
    ].sort((left, right) => left.order_id.localeCompare(right.order_id)),
    'Fulfillment backfills only proven synthetic orders and preserves legacy shipment-only provenance as unknown')
    await assertConstraintViolationInSavepoint(fulfillmentDb,
      'UPDATE fulfillment_orders SET is_synthetic=false WHERE order_id=$1', [evidencedOrder],
      'authoritative synthetic-return provenance remains immutable')
    const legacyShipment = await fulfillmentDb.query('SELECT count(*)::int AS count FROM shipments WHERE order_id=$1',
      [shipmentOnlyOrder])
    assert.equal(legacyShipment.rows[0].count, 1, 'the legacy shipment remains attached to its unknown projection')
    await fulfillmentDb.query('UPDATE fulfillment_orders SET is_synthetic=true WHERE order_id=$1',
      [shipmentOnlyOrder])
    const reconciled = await fulfillmentDb.query('SELECT is_synthetic FROM fulfillment_orders WHERE order_id=$1',
      [shipmentOnlyOrder])
    assert.equal(reconciled.rows[0].is_synthetic, true, 'unknown provenance can be reconciled once from Checkout')
    await assertConstraintViolationInSavepoint(fulfillmentDb,
      'UPDATE fulfillment_orders SET is_synthetic=false WHERE order_id=$1', [shipmentOnlyOrder],
      'reconciled Fulfillment provenance is immutable')
  } finally {
    await fulfillmentDb.query('ROLLBACK')
  }
}

async function readAudits(db, table, correlationId) {
  const result = await db.query(`SELECT actor_id,actor_type,permission,action,target_type,target_order_id::text AS target_order_id,
      scope_type,scope_id,case_reference,reason_code,outcome,correlation_id,result_count
    FROM ${table} WHERE correlation_id=$1`, [correlationId])
  return result.rows
}

async function assertAudit(correlationId, actorId, actorType, outcome, expectedReason = reasonCode) {
  const stores = [
    [checkoutDb, 'checkout_admin_order_timeline_audit_events'],
    [paymentsDb, 'payments_admin_order_timeline_audit_events'],
    [fulfillmentDb, 'fulfillment_admin_order_timeline_audit_events'],
  ]
  const records = await Promise.all(stores.map(([db, table]) => readAudits(db, table, correlationId)))
  for (const rows of records) {
    assert.equal(rows.length, 1, 'each owner service persists one case audit per read')
    const row = rows[0]
    assert.equal(row.actor_id, actorId, 'audit actor comes from verified Identity claims')
    assert.equal(row.actor_type, actorType)
    assert.equal(row.permission, 'orders.timeline.read')
    assert.equal(row.action, 'order-timeline-read')
    assert.equal(row.target_type, 'order')
    assert.equal(row.target_order_id, fulfillment.orderId)
    assert.equal(row.scope_type, 'global')
    assert.equal(row.scope_id, '*')
    assert.equal(row.case_reference, expectedReason === 'invalid_case_context' ? 'missing-case' : caseReference)
    assert.equal(row.reason_code, expectedReason)
    assert.equal(row.outcome, outcome)
    assert.equal(row.result_count > 0, outcome === 'succeeded')
    assert.ok(allowedReasons.has(row.reason_code))
    assert.ok(!JSON.stringify(row).includes('@example.test'), 'audit records contain no email or free-text reason')
  }
}

async function readMutationSnapshot(orderId) {
  const [order, statusEvents, attempts, paymentEvents, shipments, shipmentItems, returns, returnItems] = await Promise.all([
    checkoutDb.query('SELECT status FROM checkout_orders WHERE id=$1', [orderId]),
    checkoutDb.query('SELECT previous_status,status,is_baseline FROM checkout_order_status_events WHERE order_id=$1 ORDER BY id', [orderId]),
    paymentsDb.query('SELECT id::text,status,amount_minor,currency FROM payment_attempts WHERE order_id=$1 ORDER BY id', [orderId]),
    paymentsDb.query(`SELECT e.attempt_id::text,e.outcome,e.status FROM payment_events e
      JOIN payment_attempts a ON a.id=e.attempt_id WHERE a.order_id=$1 ORDER BY e.attempt_id,e.received_at`, [orderId]),
    fulfillmentDb.query('SELECT id::text,status,delivered_at FROM shipments WHERE order_id=$1 ORDER BY id', [orderId]),
    fulfillmentDb.query('SELECT i.shipment_id::text,i.seller_order_id::text,s.seller_id,i.order_item_id::text,i.quantity FROM shipment_items i JOIN shipments s ON s.id=i.shipment_id WHERE s.order_id=$1 ORDER BY i.shipment_id,i.order_item_id', [orderId]),
    fulfillmentDb.query('SELECT id::text,status,is_synthetic FROM return_requests WHERE order_id=$1 ORDER BY id', [orderId]),
    fulfillmentDb.query('SELECT return_request_id::text,seller_order_id::text,seller_id,order_item_id::text,quantity FROM return_request_items WHERE order_id=$1 ORDER BY return_request_id,order_item_id', [orderId]),
  ])
  return {
    order: order.rows,
    statusEvents: statusEvents.rows,
    attempts: attempts.rows,
    paymentEvents: paymentEvents.rows,
    shipments: shipments.rows,
    shipmentItems: shipmentItems.rows,
    returns: returns.rows,
    returnItems: returnItems.rows,
  }
}

async function verifyInternalCredentials(orderId) {
  const services = [
    { host: 'checkout:8080', key: process.env.CHECKOUT_KEY, adminKey: process.env.CHECKOUT_ADMIN_KEY,
      serviceHeader: 'X-Moda-Checkout-Admin-Key' },
    { host: 'payments:8080', key: process.env.PAYMENTS_KEY, adminKey: process.env.PAYMENTS_ADMIN_KEY,
      serviceHeader: 'X-Moda-Payments-Admin-Key' },
    { host: 'fulfillment:8080', key: process.env.FULFILLMENT_KEY, adminKey: process.env.FULFILLMENT_ADMIN_KEY,
      serviceHeader: 'X-Moda-Fulfillment-Admin-Key' },
  ]
  for (const service of services) {
    assert.ok(service.key && service.adminKey, 'each service has separate test and Admin keys')
    const path = `http://${service.host}/internal/v1/admin/orders/${orderId}/timeline`
    const trusted = {
      ...marker, 'X-Moda-Admin-Id': 'forged-admin', 'X-Moda-Admin-Actor-Type': 'admin',
      'X-Moda-Admin-Capability': 'orders.timeline.read',
      'X-Moda-Case-Reference': caseReference, 'X-Moda-Reason-Code': reasonCode,
    }
    const wrongAdmin = await fetch(path, { headers: { ...trusted, 'X-Service-Key': service.key,
      [service.serviceHeader]: 'wrong-admin-secret' } })
    assert.equal(wrongAdmin.status, 401, `${service.host} rejects a wrong Admin key`)
    const wrongService = await fetch(path, { headers: { ...trusted, 'X-Service-Key': 'wrong-service-secret',
      [service.serviceHeader]: service.adminKey } })
    assert.equal(wrongService.status, 401, `${service.host} rejects a wrong service key`)
    const invalidCaseCorrelation = randomUUID().replaceAll('-', '')
    const invalidCaseHeaders = {
      ...trusted,
      'X-Moda-Case-Reference': 'ORDER.4111.1111.1111.1111',
      'X-Correlation-ID': invalidCaseCorrelation,
      'X-Service-Key': service.key,
      [service.serviceHeader]: service.adminKey,
    }
    if (service.host === 'fulfillment:8080')
      invalidCaseHeaders['X-Moda-Checkout-Verified-Synthetic'] = 'true'
    const invalidDirectCase = await fetch(path, { headers: invalidCaseHeaders })
    assert.equal(invalidDirectCase.status, 400,
      `${service.host} independently rejects payment-number-like case references`)
    const auditStore = service.host === 'checkout:8080'
      ? [checkoutDb, 'checkout_admin_order_timeline_audit_events']
      : service.host === 'payments:8080'
        ? [paymentsDb, 'payments_admin_order_timeline_audit_events']
        : [fulfillmentDb, 'fulfillment_admin_order_timeline_audit_events']
    const invalidDirectAudit = await readAudits(...auditStore, invalidCaseCorrelation)
    assert.equal(invalidDirectAudit.length, 1)
    assert.equal(invalidDirectAudit[0].case_reference, 'missing-case',
      `${service.host} normalizes invalid internal context before persisting it`)
    assert.equal(invalidDirectAudit[0].reason_code, 'invalid_case_context')
    if (service.host === 'fulfillment:8080') {
      const correlationId = randomUUID().replaceAll('-', '')
      const missingCheckoutProof = await fetch(path, { headers: { ...trusted,
        'X-Correlation-ID': correlationId, 'X-Service-Key': service.key,
        [service.serviceHeader]: service.adminKey } })
      assert.equal(missingCheckoutProof.status, 403,
        'Fulfillment requires the API gateway’s private Checkout verification before exposing synthetic facts')
      const proofAudit = await readAudits(fulfillmentDb,
        'fulfillment_admin_order_timeline_audit_events', correlationId)
      assert.equal(proofAudit.length, 1)
      assert.equal(proofAudit[0].outcome, 'denied')
      assert.equal(proofAudit[0].reason_code, 'missing_verified_order_provenance')
    }
  }
}

async function createNonSyntheticOrder() {
  const orderId = randomUUID()
  const quoteId = randomUUID()
  const cartId = randomUUID()
  const customerId = `timeline-nonsynthetic-${randomUUID()}`
  await checkoutDb.query('INSERT INTO carts (id,customer_id,is_active) VALUES ($1,$2,false)', [cartId, customerId])
  await checkoutDb.query(`INSERT INTO checkout_quotes
    (id,customer_id,cart_id,cart_version,currency,merchandise_subtotal_minor,issued_at,expires_at,payable_total_minor)
    VALUES ($1,$2,$3,0,'TRY',1000,clock_timestamp(),clock_timestamp()+interval '5 minutes',1000)`,
  [quoteId, customerId, cartId])
  await checkoutDb.query(`INSERT INTO checkout_orders
    (id,customer_id,idempotency_key,request_fingerprint,quote_id,cart_id,cart_version,status,currency,
     merchandise_subtotal_minor,payable_total_minor,is_synthetic)
    VALUES ($1,$2,$3,$4,$5,$6,0,'reservation_pending','TRY',1000,1000,false)`,
  [orderId, customerId, `timeline-${randomUUID()}`, '0'.repeat(64), quoteId, cartId])
  return { orderId, quoteId, cartId, customerId }
}

async function createSyntheticCheckoutOrder(label) {
  const orderId = randomUUID()
  const quoteId = randomUUID()
  const cartId = randomUUID()
  const customerId = `timeline-legacy-${label}-${randomUUID()}`
  await checkoutDb.query('INSERT INTO carts (id,customer_id,is_active) VALUES ($1,$2,false)', [cartId, customerId])
  await checkoutDb.query(`INSERT INTO checkout_quotes
    (id,customer_id,cart_id,cart_version,currency,merchandise_subtotal_minor,issued_at,expires_at,payable_total_minor)
    VALUES ($1,$2,$3,0,'TRY',2500,clock_timestamp(),clock_timestamp()+interval '5 minutes',2500)`,
  [quoteId, customerId, cartId])
  await checkoutDb.query(`INSERT INTO checkout_orders
    (id,customer_id,idempotency_key,request_fingerprint,quote_id,cart_id,cart_version,status,currency,
     merchandise_subtotal_minor,payable_total_minor,payment_event_id,paid_at,is_synthetic)
    VALUES ($1,$2,$3,$4,$5,$6,0,'confirmed','TRY',2500,2500,$7,clock_timestamp(),true)`,
  [orderId, customerId, `timeline-${randomUUID()}`, '1'.repeat(64), quoteId, cartId,
    `legacy-timeline-payment-${randomUUID()}`])
  return { orderId, quoteId, cartId, customerId }
}

async function addLegacyShipmentProjection(order, syntheticProvenance) {
  const sellerOrderId = randomUUID()
  const orderItemId = randomUUID()
  const shipmentId = randomUUID()
  const sellerId = `legacy-${randomUUID().slice(0, 8)}`
  const trackingNumber = `LEGACY-TRACK-${randomUUID().slice(0, 8)}`
  if (syntheticProvenance === null) {
    await fulfillmentDb.query(`INSERT INTO fulfillment_orders (order_id,customer_id,source_status)
      VALUES ($1,$2,'confirmed')`, [order.orderId, order.customerId])
  } else {
    await fulfillmentDb.query(`INSERT INTO fulfillment_orders (order_id,customer_id,source_status,is_synthetic)
      VALUES ($1,$2,'confirmed',$3)`, [order.orderId, order.customerId, syntheticProvenance])
  }
  await fulfillmentDb.query(`INSERT INTO fulfillment_seller_orders (seller_order_id,order_id,seller_id,seller_name)
    VALUES ($1,$2,$3,'Synthetic legacy boutique')`, [sellerOrderId, order.orderId, sellerId])
  await fulfillmentDb.query(`INSERT INTO fulfillment_order_items (order_item_id,seller_order_id,ordered_quantity)
    VALUES ($1,$2,4)`, [orderItemId, sellerOrderId])
  await fulfillmentDb.query(`INSERT INTO shipments
    (id,order_id,seller_order_id,seller_id,carrier,tracking_number,status,idempotency_key,payload_fingerprint)
    VALUES ($1,$2,$3,$4,'Legacy test carrier',$5,'in_transit',$6,$7)`,
  [shipmentId, order.orderId, sellerOrderId, sellerId, trackingNumber,
    `legacy-${randomUUID()}`, '2'.repeat(64)])
  await fulfillmentDb.query(`INSERT INTO shipment_items (shipment_id,seller_order_id,order_item_id,quantity)
    VALUES ($1,$2,$3,3)`, [shipmentId, sellerOrderId, orderItemId])
  return { sellerOrderId, orderItemId, shipmentId, sellerId, trackingNumber }
}

async function addLegacyReturnProjection(order, shipment, syntheticProvenance = false) {
  const returnRequestId = randomUUID()
  const quantity = 1
  await fulfillmentDb.query(`INSERT INTO return_requests
    (id,order_id,customer_id,idempotency_key,payload_fingerprint,reason,is_synthetic)
    VALUES ($1,$2,$3,$4,$5,'Generated legacy return fixture',$6)`,
  [returnRequestId, order.orderId, order.customerId, `legacy-return-${randomUUID()}`, '3'.repeat(64), syntheticProvenance])
  await fulfillmentDb.query(`INSERT INTO return_request_items
    (return_request_id,order_id,seller_order_id,seller_id,order_item_id,quantity)
    VALUES ($1,$2,$3,$4,$5,$6)`,
  [returnRequestId, order.orderId, shipment.sellerOrderId, shipment.sellerId, shipment.orderItemId, quantity])
  return { returnRequestId, orderItemId: shipment.orderItemId, sellerOrderId: shipment.sellerOrderId,
    sellerId: shipment.sellerId, quantity }
}

try {
  await Promise.all([checkoutDb.connect(), paymentsDb.connect(), fulfillmentDb.connect()])
  await verifyCheckoutTimelineMigration()
  await verifyFulfillmentTimelineMigration()
  await verifyInternalCredentials(fulfillment.orderId)

  await signInApi(admin, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local', marker)
  await signInApi(operator, 'operator', process.env.MODA_OPERATOR_PASSWORD || 'operator-local', marker)
  await signInApi(customer, fulfillment.customerEmail, 'Local-fulfillment-customer-1!', marker)
  await signInApi(seller, 'deniz', process.env.MODA_DENIZ_PASSWORD || 'deniz-local', marker)
  const [adminSession, operatorSession, customerSession, sellerSession] = await Promise.all([
    admin.get('/api/v1/auth/session', { headers: marker }).then(response => response.json()),
    operator.get('/api/v1/auth/session', { headers: marker }).then(response => response.json()),
    customer.get('/api/v1/auth/session', { headers: marker }).then(response => response.json()),
    seller.get('/api/v1/auth/session', { headers: marker }).then(response => response.json()),
  ])
  assert.equal(adminSession.role, 'Admin')
  assert.equal(operatorSession.role, 'Admin')
  assert.equal(customerSession.role, 'Customer')
  assert.equal(sellerSession.role, 'Seller')
  operatorId = operatorSession.id
  const route = `/api/v1/admin/orders/${fulfillment.orderId}/timeline`
  const forgedHeaders = { ...safeHeaders(), 'X-Moda-Admin-Id': adminSession.id,
    'X-Moda-Admin-Actor-Type': 'admin', 'X-Moda-Admin-Capability': 'orders.timeline.read' }

  const anonymousDenied = await anonymous.get(route, { headers: safeHeaders() })
  assert.equal(anonymousDenied.status(), 401, 'anonymous callers cannot read order timelines')
  const operatorDenied = await operator.get(route, { headers: forgedHeaders })
  assert.equal(operatorDenied.status(), 403, 'an Admin without the global grant is denied')
  await assertAudit(operatorDenied.headers()['x-correlation-id'], operatorSession.id, 'admin', 'denied', 'denied_role_or_grant')
  const customerDenied = await customer.get(route, { headers: safeHeaders() })
  assert.equal(customerDenied.status(), 403, 'Customers cannot read Admin order timelines')
  await assertAudit(customerDenied.headers()['x-correlation-id'], customerSession.subjectId, 'customer', 'denied', 'denied_role_or_grant')
  const sellerDenied = await seller.get(route, { headers: safeHeaders() })
  assert.equal(sellerDenied.status(), 403, 'Sellers cannot read Admin order timelines')
  await assertAudit(sellerDenied.headers()['x-correlation-id'], sellerSession.subjectId, 'seller', 'denied', 'denied_role_or_grant')

  const invalidCase = await admin.get(route, { headers: { ...marker, 'X-Moda-Reason-Code': reasonCode } })
  assert.equal(invalidCase.status(), 400)
  await assertAudit(invalidCase.headers()['x-correlation-id'], adminSession.id, 'admin', 'denied', 'invalid_case_context')
  const paymentNumberLikeCase = 'ORDER.4111.1111.1111.1111'
  const invalidPaymentCase = await admin.get(route, { headers: {
    ...marker, 'X-Moda-Case-Reference': paymentNumberLikeCase, 'X-Moda-Reason-Code': reasonCode,
  } })
  assert.equal(invalidPaymentCase.status(), 400,
    'order timeline rejects payment-number-like case references before reading service data')
  await assertAudit(invalidPaymentCase.headers()['x-correlation-id'], adminSession.id, 'admin', 'denied',
    'invalid_case_context')
  const invalidPaymentCaseAudits = await Promise.all([
    readAudits(checkoutDb, 'checkout_admin_order_timeline_audit_events', invalidPaymentCase.headers()['x-correlation-id']),
    readAudits(paymentsDb, 'payments_admin_order_timeline_audit_events', invalidPaymentCase.headers()['x-correlation-id']),
    readAudits(fulfillmentDb, 'fulfillment_admin_order_timeline_audit_events', invalidPaymentCase.headers()['x-correlation-id']),
  ])
  assert.equal(JSON.stringify(invalidPaymentCaseAudits).includes('4111'), false,
    'order timeline denials persist only the safe missing-case marker')
  const invalidReason = await admin.get(route, { headers: { ...marker, 'X-Moda-Case-Reference': caseReference,
    'X-Moda-Reason-Code': 'buyer@example.test card 4111-1111-1111-1111' } })
  assert.equal(invalidReason.status(), 400, 'caller-provided reason text is rejected')
  await assertAudit(invalidReason.headers()['x-correlation-id'], adminSession.id, 'admin', 'denied', 'invalid_reason_code')
  const missingMarker = await admin.get(route, { headers: {
    'X-Moda-Case-Reference': caseReference, 'X-Moda-Reason-Code': reasonCode,
  } })
  assert.equal(missingMarker.status(), 403, 'the read request marker is required')
  await assertAudit(missingMarker.headers()['x-correlation-id'], adminSession.id, 'admin', 'denied', 'missing_request_marker')

  const grant = await admin.put(`/api/v1/admin/accounts/${operatorId}/grants`, {
    headers: marker,
    data: { changes: [{ capability: 'orders.timeline.read', scopeType: 'global', scopeId: '*',
      granted: true, reason: 'Review the synthetic two-boutique order timeline' }] },
  })
  assert.equal(grant.status(), 204, 'Identity permits the exact global timeline capability')
  const grantedSession = await (await operator.get('/api/v1/auth/session', { headers: marker })).json()
  assert.ok(grantedSession.adminGrants?.some(item => item.capability === 'orders.timeline.read' &&
    item.scopeType === 'global' && item.scopeId === '*'))

  const before = await readMutationSnapshot(fulfillment.orderId)
  const success = await operator.get(route, { headers: safeHeaders() })
  assert.equal(success.status(), 200)
  assert.equal(success.headers()['cache-control'], 'no-store')
  const snapshot = await success.json()
  assert.deepEqual(Object.keys(snapshot).sort(), [
    'createdAt', 'currency', 'fulfillment', 'orderId', 'payableTotalMinor', 'payments', 'status', 'statusEvents',
  ], 'the public response exposes only the documented safe summary contract')
  assert.equal(snapshot.orderId, fulfillment.orderId)
  assert.equal(snapshot.status, 'confirmed')
  assert.ok(snapshot.statusEvents.length >= 1)
  assert.equal(snapshot.payments.attempts.length, 1)
  assert.equal(snapshot.payments.attempts[0].attemptId, fulfillment.paymentAttemptId)
  assert.ok(snapshot.payments.events.length >= 1)
  assert.equal(snapshot.fulfillment.shipments.length, 2)
  assert.equal(snapshot.fulfillment.returns.length, 2)
  assert.deepEqual(new Set(snapshot.fulfillment.shipments.map(item => item.sellerId)), new Set(['deniz', 'kiyi']))
  assert.ok(snapshot.fulfillment.shipments.every(item => item.items.length > 0))
  assert.ok(snapshot.fulfillment.returns.every(item => item.items.length > 0))
  const expectedShipmentLines = before.shipmentItems.map(item => ({
    shipmentId: item.shipment_id,
    sellerOrderId: item.seller_order_id,
    sellerId: item.seller_id,
    orderItemId: item.order_item_id,
    quantity: item.quantity,
  })).sort((first, second) => [first.shipmentId, first.orderItemId].join(':')
    .localeCompare([second.shipmentId, second.orderItemId].join(':')))
  const actualShipmentLines = snapshot.fulfillment.shipments.flatMap(shipment => shipment.items.map(item => ({
    shipmentId: shipment.shipmentId,
    sellerOrderId: item.sellerOrderId,
    sellerId: item.sellerId,
    orderItemId: item.orderItemId,
    quantity: item.quantity,
  }))).sort((first, second) => [first.shipmentId, first.orderItemId].join(':')
    .localeCompare([second.shipmentId, second.orderItemId].join(':')))
  assert.deepEqual(actualShipmentLines, expectedShipmentLines,
    'timeline shipment cards expose each exact seller-owned order line and quantity')
  const expectedReturnLines = before.returnItems.map(item => ({
    returnRequestId: item.return_request_id,
    sellerOrderId: item.seller_order_id,
    sellerId: item.seller_id,
    orderItemId: item.order_item_id,
    quantity: item.quantity,
  })).sort((first, second) => [first.returnRequestId, first.orderItemId].join(':')
    .localeCompare([second.returnRequestId, second.orderItemId].join(':')))
  const actualReturnLines = snapshot.fulfillment.returns.flatMap(returnRequest => returnRequest.items.map(item => ({
    returnRequestId: returnRequest.returnRequestId,
    sellerOrderId: item.sellerOrderId,
    sellerId: item.sellerId,
    orderItemId: item.orderItemId,
    quantity: item.quantity,
  }))).sort((first, second) => [first.returnRequestId, first.orderItemId].join(':')
    .localeCompare([second.returnRequestId, second.orderItemId].join(':')))
  assert.deepEqual(actualReturnLines, expectedReturnLines,
    'timeline return cards expose each exact seller-owned order line and quantity')
  const partialReturn = snapshot.fulfillment.returns.find(item => item.returnRequestId === fulfillment.returnRequestId)
  assert.ok(partialReturn, 'the timeline includes the configured partial return')
  assert.deepEqual(partialReturn.items, [{
    orderItemId: fulfillment.returnItemOrderItemId,
    sellerOrderId: fulfillment.returnSellerOrderId,
    sellerId: fulfillment.returnSellerId,
    quantity: fulfillment.returnItemQuantity,
  }], 'the timeline preserves the exact partial-return line identity and requested quantity')
  assert.ok(partialReturn.items[0].quantity < fulfillment.returnItemOrderedQuantity,
    'the visible return quantity remains partial relative to the delivered order line')
  const publicBody = JSON.stringify(snapshot)
  for (const forbidden of [fulfillment.customerEmail, ...Object.values(fulfillment.trackingNumbers),
    'customerId', 'customerName', 'sellerName', 'trackingNumber', 'addressLine', 'deliveryAddress',
    'idempotencyKey', 'cardNumber', 'providerPayload', 'sellerSplits', 'reason'])
    assert.equal(publicBody.toLowerCase().includes(forbidden.toLowerCase()), false,
      `the Admin timeline response omits ${forbidden}`)
  const auditCorrelation = success.headers()['x-correlation-id']
  await assertAudit(auditCorrelation, operatorSession.id, 'admin', 'succeeded')
  const successCounts = await Promise.all([
    readAudits(checkoutDb, 'checkout_admin_order_timeline_audit_events', auditCorrelation),
    readAudits(paymentsDb, 'payments_admin_order_timeline_audit_events', auditCorrelation),
    readAudits(fulfillmentDb, 'fulfillment_admin_order_timeline_audit_events', auditCorrelation),
  ])
  assert.ok(successCounts.every(rows => rows[0].result_count >= 1))
  for (const [db, table] of [
    [checkoutDb, 'checkout_admin_order_timeline_audit_events'],
    [paymentsDb, 'payments_admin_order_timeline_audit_events'],
    [fulfillmentDb, 'fulfillment_admin_order_timeline_audit_events'],
  ]) {
    await assert.rejects(db.query(`UPDATE ${table} SET result_count=result_count WHERE correlation_id=$1`,
      [auditCorrelation]), error => error.code === '23514',
    `${table} rejects edits to access history`)
  }
  assert.deepEqual(await readMutationSnapshot(fulfillment.orderId), before,
    'reading the timeline leaves Checkout, Payments, shipments, and returns unchanged')

  const unknownId = randomUUID()
  const unknown = await operator.get(`/api/v1/admin/orders/${unknownId}/timeline`, { headers: safeHeaders() })
  assert.equal(unknown.status(), 404, 'unknown orders are not distinguishable from non-synthetic orders')
  const unknownAudit = await readAudits(checkoutDb, 'checkout_admin_order_timeline_audit_events',
    unknown.headers()['x-correlation-id'])
  assert.equal(unknownAudit.length, 1)
  assert.equal(unknownAudit[0].outcome, 'not-found')
  assert.equal((await readAudits(paymentsDb, 'payments_admin_order_timeline_audit_events',
    unknown.headers()['x-correlation-id'])).length, 0, 'Checkout preflight prevents downstream fanout on not-found')

  nonSyntheticOrder = await createNonSyntheticOrder()
  const hiddenNonSyntheticShipment = await addLegacyShipmentProjection(nonSyntheticOrder, null)
  const nonSynthetic = await operator.get(`/api/v1/admin/orders/${nonSyntheticOrder.orderId}/timeline`, {
    headers: safeHeaders(),
  })
  assert.equal(nonSynthetic.status(), 404, 'known non-synthetic orders remain hidden')
  const nonSyntheticAudit = await readAudits(checkoutDb, 'checkout_admin_order_timeline_audit_events',
    nonSynthetic.headers()['x-correlation-id'])
  assert.equal(nonSyntheticAudit[0].outcome, 'not-found')
  const stillUnknown = await fulfillmentDb.query(
    'SELECT is_synthetic FROM fulfillment_orders WHERE order_id=$1', [nonSyntheticOrder.orderId])
  assert.equal(stillUnknown.rows[0].is_synthetic, null,
    'a Checkout non-synthetic result does not reconcile unknown Fulfillment provenance')
  assert.equal((await fulfillmentDb.query(
    'SELECT count(*)::int AS count FROM shipments WHERE id=$1', [hiddenNonSyntheticShipment.shipmentId])).rows[0].count, 1,
  'the legacy shipment remains stored but is not exposed by the exact-ID Admin timeline')
  const nonSyntheticFulfillmentAudit = await readAudits(fulfillmentDb,
    'fulfillment_admin_order_timeline_audit_events', nonSynthetic.headers()['x-correlation-id'])
  assert.equal(nonSyntheticFulfillmentAudit.length, 0,
    'Checkout preflight prevents Fulfillment fanout for a known non-synthetic order')
  // The integration database is ephemeral. Keep this generated, non-PII fixture
  // and its immutable status baseline so the append-only history is never bypassed.
  nonSyntheticOrder = null

  const legacyShipmentOrder = await createSyntheticCheckoutOrder('shipment-only')
  const legacyShipment = await addLegacyShipmentProjection(legacyShipmentOrder, null)
  const legacyFalseReturn = await addLegacyReturnProjection(legacyShipmentOrder, legacyShipment)
  const legacyTimelineResponse = await operator.get(
    `/api/v1/admin/orders/${legacyShipmentOrder.orderId}/timeline`, { headers: safeHeaders() })
  assert.equal(legacyTimelineResponse.status(), 200,
    'Checkout provenance makes an old shipment-only Fulfillment projection visible')
  const legacyTimeline = await legacyTimelineResponse.json()
  assert.equal(legacyTimeline.orderId, legacyShipmentOrder.orderId)
  assert.equal(legacyTimeline.fulfillment.shipments.length, 1)
  assert.deepEqual(legacyTimeline.fulfillment.shipments[0].items, [{
    orderItemId: legacyShipment.orderItemId,
    sellerOrderId: legacyShipment.sellerOrderId,
    sellerId: legacyShipment.sellerId,
    quantity: 3,
  }])
  assert.deepEqual(legacyTimeline.fulfillment.returns, [{
    returnRequestId: legacyFalseReturn.returnRequestId,
    status: 'requested',
    createdAt: legacyTimeline.fulfillment.returns[0].createdAt,
    items: [{
      orderItemId: legacyFalseReturn.orderItemId,
      sellerOrderId: legacyFalseReturn.sellerOrderId,
      sellerId: legacyFalseReturn.sellerId,
      quantity: legacyFalseReturn.quantity,
    }],
  }], 'a Checkout-verified synthetic parent exposes legacy return facts despite the child’s old false default')
  assert.equal(JSON.stringify(legacyTimeline).includes(legacyShipment.trackingNumber), false,
    'reconciled legacy shipment tracking remains private')
  assert.equal(JSON.stringify(legacyTimeline).includes('Generated legacy return fixture'), false,
    'the exact-order timeline never exposes legacy raw return text')
  const reconciledLegacy = await fulfillmentDb.query(
    'SELECT is_synthetic FROM fulfillment_orders WHERE order_id=$1', [legacyShipmentOrder.orderId])
  assert.equal(reconciledLegacy.rows[0].is_synthetic, true,
    'the trusted Checkout read reconciles NULL provenance exactly once')
  const legacyReturnProvenance = await fulfillmentDb.query(
    'SELECT is_synthetic FROM return_requests WHERE id=$1', [legacyFalseReturn.returnRequestId])
  assert.equal(legacyReturnProvenance.rows[0].is_synthetic, false,
    'the timeline relies on authoritative parent provenance without rewriting legacy child facts')
  await assert.rejects(fulfillmentDb.query(
    'UPDATE fulfillment_orders SET is_synthetic=false WHERE order_id=$1', [legacyShipmentOrder.orderId]),
  error => error.code === '23514', 'the verified legacy provenance is immutable after reconciliation')
  const legacyCorrelation = legacyTimelineResponse.headers()['x-correlation-id']
  const legacyFulfillmentAudit = await readAudits(fulfillmentDb,
    'fulfillment_admin_order_timeline_audit_events', legacyCorrelation)
  assert.equal(legacyFulfillmentAudit.length, 1)
  assert.equal(legacyFulfillmentAudit[0].outcome, 'succeeded')
  assert.equal(legacyFulfillmentAudit[0].result_count, 2,
    'Fulfillment audit counts the visible legacy shipment and return facts')

  const contradictoryOrder = await createSyntheticCheckoutOrder('known-false')
  const contradictoryShipment = await addLegacyShipmentProjection(contradictoryOrder, false)
  const contradictoryResponse = await operator.get(
    `/api/v1/admin/orders/${contradictoryOrder.orderId}/timeline`, { headers: safeHeaders() })
  assert.equal(contradictoryResponse.status(), 503,
    'a known non-synthetic Fulfillment projection fails closed against Checkout synthetic provenance')
  const contradictoryBody = await contradictoryResponse.json()
  for (const field of ['orderId', 'statusEvents', 'payments', 'fulfillment', 'shipments'])
    assert.equal(Object.hasOwn(contradictoryBody, field), false,
      `a provenance conflict response contains no partial ${field}`)
  const knownFalse = await fulfillmentDb.query(
    'SELECT is_synthetic FROM fulfillment_orders WHERE order_id=$1', [contradictoryOrder.orderId])
  assert.equal(knownFalse.rows[0].is_synthetic, false,
    'the contradictory known-false provenance is not overwritten')
  const contradictoryAudit = await readAudits(fulfillmentDb,
    'fulfillment_admin_order_timeline_audit_events', contradictoryResponse.headers()['x-correlation-id'])
  assert.equal(contradictoryAudit.length, 1)
  assert.equal(contradictoryAudit[0].outcome, 'not-found')
  assert.equal(JSON.stringify(contradictoryAudit[0]).includes(contradictoryShipment.trackingNumber), false)

  const ui = await browser.newPage({ baseURL, viewport: { width: 1280, height: 900 } })
  try {
    await signInPage(ui, 'operator', process.env.MODA_OPERATOR_PASSWORD || 'operator-local')
    const panel = ui.locator('.admin-order-timeline')
    await panel.waitFor()
    const orderInput = panel.getByLabel('Exact order ID')
    const caseInput = panel.getByLabel('Support case reference')
    await orderInput.focus()
    await ui.keyboard.press('Tab')
    assert.equal(await ui.evaluate(() => document.activeElement?.getAttribute('name')), 'caseReference',
      'keyboard tab order moves from exact order ID to case reference')
    await ui.keyboard.press('Tab')
    assert.equal(await ui.evaluate(() => document.activeElement?.tagName), 'BUTTON',
      'keyboard tab order reaches the timeline submit button')

    await caseInput.fill('ORDER.4111.1111.1111.1111')
    assert.equal(await caseInput.evaluate(input => input.validity.valid), false,
      'the order timeline form blocks payment-number-like case references')
    await caseInput.fill(caseReference)

    const emptyId = randomUUID()
    let releaseEmptyTimeline
    let signalEmptyRouteStarted
    const emptyRouteStarted = new Promise(resolve => { signalEmptyRouteStarted = resolve })
    await ui.route(/\/api\/v1\/admin\/orders\/[^/]+\/timeline$/, async routeRequest => {
      signalEmptyRouteStarted()
      await new Promise(resolve => { releaseEmptyTimeline = resolve })
      await routeRequest.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
        orderId: emptyId, status: 'confirmed', currency: 'TRY', payableTotalMinor: 0,
        createdAt: new Date().toISOString(), statusEvents: [], payments: { attempts: [], events: [] },
        fulfillment: { shipments: [], returns: [] },
      }) })
    })
    await orderInput.fill(emptyId)
    await caseInput.fill(caseReference)
    const pending = ui.getByRole('button', { name: 'Search order timeline', exact: true }).click()
    await emptyRouteStarted
    await ui.locator('.admin-order-timeline[aria-busy="true"]').waitFor()
    await panel.getByRole('status').filter({ hasText: 'Loading order history…' }).waitFor()
    releaseEmptyTimeline()
    await pending
    await ui.getByText('No lifecycle events are available for this order.', { exact: true }).waitFor()
    await ui.unrouteAll()

    await orderInput.fill(fulfillment.orderId)
    await caseInput.fill(caseReference)
    await panel.getByRole('button', { name: 'Search order timeline', exact: true }).click()
    await panel.locator('.admin-order-timeline-events li').first().waitFor()
    assert.ok(await panel.getByText('Current order status', { exact: true }).count())
    for (const line of [...actualShipmentLines, ...actualReturnLines]) {
      assert.ok(await panel.locator('.admin-order-timeline-line').getByText(line.orderItemId, { exact: true }).count(),
        `the timeline visibly identifies order item ${line.orderItemId}`)
    }
    const partialReturnCard = panel.locator('.admin-order-timeline-event--fulfillment')
      .filter({ hasText: 'Return request' }).filter({ hasText: fulfillment.returnItemOrderItemId })
    const partialReturnLine = partialReturnCard.locator('.admin-order-timeline-line')
    assert.ok(await panel.getByRole('list', { name: 'Affected order lines' }).count(),
      'the line details are exposed as an accessibly named list')
    assert.ok(await panel.getByText('Order item ID', { exact: true }).count())
    assert.ok(await panel.getByText('Seller ID', { exact: true }).count())
    assert.equal(await partialReturnLine.count(), 1, 'the partial-return card shows exactly one affected order line')
    assert.equal(await partialReturnLine.getByText(fulfillment.returnItemOrderItemId, { exact: true }).count(), 1)
    assert.equal(await partialReturnLine.getByText(fulfillment.returnSellerId, { exact: true }).count(), 1)
    assert.equal(await partialReturnLine.getByText(String(fulfillment.returnItemQuantity), { exact: true }).count(), 1,
      'the partial-return card visibly shows the configured returned quantity')
    for (const viewport of [{ width: 320, height: 844 }, { width: 768, height: 1024 }, { width: 1440, height: 900 }]) {
      await ui.setViewportSize(viewport)
      const panelLayout = await panel.evaluate(element => {
        const panelBounds = element.getBoundingClientRect()
        const offenders = [...element.querySelectorAll('*')].flatMap(child => {
          const rect = child.getBoundingClientRect()
          const outsidePanel = rect.left < panelBounds.left - 1 || rect.right > panelBounds.right + 1
          const hasInternalOverflow = child.clientWidth > 0 && child.scrollWidth > child.clientWidth + 1
          if (!outsidePanel && !hasInternalOverflow) return []
          const classes = [...child.classList].slice(0, 3).map(name => `.${name}`).join('')
          const selector = `${child.tagName.toLowerCase()}${child.id ? `#${child.id}` : ''}${classes}`
          return [{ selector, left: Math.round(rect.left), right: Math.round(rect.right),
            width: Math.round(rect.width), clientWidth: child.clientWidth, scrollWidth: child.scrollWidth }]
        }).slice(0, 12)
        return { failed: element.scrollWidth > element.clientWidth + 1 ||
          panelBounds.left < -1 || panelBounds.right > document.documentElement.clientWidth + 1,
          panel: { left: Math.round(panelBounds.left), right: Math.round(panelBounds.right),
            clientWidth: element.clientWidth, scrollWidth: element.scrollWidth }, offenders }
      })
      assert.equal(panelLayout.failed, false,
        `the Admin timeline fits its viewport at ${viewport.width}px: ${JSON.stringify(panelLayout)}`)
    }
    await ui.getByRole('button', { name: 'Türkçe', exact: true }).click()
    await panel.getByRole('heading', { level: 2, name: 'Sipariş zaman çizelgesi', exact: true }).waitFor()
    await panel.getByLabel('Tam sipariş kimliği').waitFor()
    await panel.getByRole('list', { name: 'İlgili sipariş kalemleri' }).first().waitFor()
    await panel.getByText('Sipariş kalemi kimliği', { exact: true }).first().waitFor()

    await ui.route(/\/api\/v1\/admin\/orders\/[^/]+\/timeline$/, async routeRequest => {
      await routeRequest.fulfill({ status: 503, contentType: 'application/problem+json',
        body: JSON.stringify({ title: 'Order timeline is temporarily unavailable.' }) })
    })
    await panel.getByLabel('Tam sipariş kimliği').fill(fulfillment.orderId)
    await panel.getByLabel('Destek vaka referansı').fill(caseReference)
    await panel.getByRole('button', { name: 'Sipariş zaman çizelgesini ara', exact: true }).click()
    await panel.getByRole('alert').waitFor()
    await panel.getByText('Sipariş zaman çizelgesi yüklenemedi. Kimliği ve erişim yetkinizi kontrol edip yeniden deneyin.',
      { exact: true }).waitFor()
  } finally {
    await ui.close()
  }

  state.fulfillment.timelineSnapshot = snapshot
  state.fulfillment.timelineOperatorId = operatorId
  state.fulfillment.timelineCaseReference = caseReference
  await writeFile('/teststate/pilot-restart.json', JSON.stringify(state, null, 2), 'utf8')
  console.log('Verified the exact-ID synthetic Admin timeline, per-service audits, privacy, role/grant boundaries, read-only state, migration upgrade baselines, and accessible responsive UI:', fulfillment.orderId)
} catch (error) {
  const detail = String(error instanceof Error ? error.stack ?? error.message : error)
    .split('\n').slice(0, 5).join(' | ').slice(0, 1200)
  const annotation = detail.replace(/%/g, '%25').replace(/\r/g, '%0D')
    .replace(/\n/g, '%0A').replace(/:/g, '%3A').replace(/,/g, '%2C')
  console.log(`::error title=Admin order timeline failed::${annotation}`)
  throw error
} finally {
  // Keep this synthetic grant through the explicit service restart; pilot-restart.mjs
  // verifies the same timeline, then revokes it in its finally block.
  await Promise.all([checkoutDb.end(), paymentsDb.end(), fulfillmentDb.end()])
  await Promise.all([admin.dispose(), operator.dispose(), customer.dispose(), seller.dispose(), anonymous.dispose()])
  await browser.close()
}
