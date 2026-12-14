import assert from 'node:assert/strict'
import { createHmac, randomUUID } from 'node:crypto'
import { readFile } from 'node:fs/promises'
import { chromium, request as playwrightRequest } from 'playwright'
import pg from 'pg'
import { signInApi, signInPage } from './mfa.mjs'

const baseURL = 'http://storefront'
const runId = 'payment-exceptions-' + Date.now().toString(36) + '-' + randomUUID().slice(0, 8)
const headers = { 'X-Moda-Request': '1' }
const paymentsKey = process.env.PAYMENTS_KEY
const webhookSecret = process.env.PAYMENT_WEBHOOK_SECRET
assert.ok(paymentsKey, 'PAYMENTS_KEY is required')
assert.ok(webhookSecret && Buffer.byteLength(webhookSecret) >= 32, 'PAYMENT_WEBHOOK_SECRET is required')

const admin = await playwrightRequest.newContext({ baseURL })
const operator = await playwrightRequest.newContext({ baseURL })
const seller = await playwrightRequest.newContext({ baseURL })
const anonymous = await playwrightRequest.newContext({ baseURL })
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })
const paymentsDb = new pg.Client({
  host: process.env.PAYMENTS_TEST_DB_HOST || 'payments-db',
  port: Number(process.env.PAYMENTS_TEST_DB_PORT || 5432),
  database: process.env.PAYMENTS_TEST_DB_NAME || 'payments',
  user: process.env.PAYMENTS_TEST_DB_USER || 'payments',
  password: process.env.PAYMENTS_TEST_DB_PASSWORD || 'payments-local',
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
const fulfillmentDb = new pg.Client({
  host: process.env.FULFILLMENT_TEST_DB_HOST || 'fulfillment-db',
  port: Number(process.env.FULFILLMENT_TEST_DB_PORT || 5432),
  database: process.env.FULFILLMENT_TEST_DB_NAME || 'fulfillment',
  user: process.env.FULFILLMENT_TEST_DB_USER || 'fulfillment',
  password: process.env.FULFILLMENT_TEST_DB_PASSWORD || 'fulfillment-local',
  connectionTimeoutMillis: 5000,
})
const identityDb = new pg.Client({
  host: process.env.IDENTITY_TEST_DB_HOST || 'identity-db',
  port: Number(process.env.IDENTITY_TEST_DB_PORT || 5432),
  database: process.env.IDENTITY_TEST_DB_NAME || 'identity',
  user: process.env.IDENTITY_TEST_DB_USER || 'identity',
  password: process.env.IDENTITY_TEST_DB_PASSWORD || 'identity-local',
  connectionTimeoutMillis: 5000,
})

const route = '/api/v1/admin/payment-exceptions'
const capability = 'payments.reconciliation.read'
const caseReference = `CASE-${runId}`
const reasonCode = 'late_capture_review'
const piiReason = 'customer@example.com payment card 4111-1111-1111-1111'
const safeReasonCodes = new Set([
  'late_capture_review', 'invalid_case_context', 'invalid_reason_code', 'invalid_pagination',
  'missing_request_marker', 'denied_role_or_grant',
])
const caseHeaders = { ...headers, 'X-Moda-Case-Reference': caseReference, 'X-Moda-Reason-Code': reasonCode }
let operatorId
let capabilityGranted = false
let paymentsDbConnected = false
let checkoutDbConnected = false
let fulfillmentDbConnected = false
let identityDbConnected = false

function signEvent(event) {
  const canonical = [event.eventId, event.attemptId, String(event.amountMinor), event.currency, event.outcome].join('\n')
  return 'sha256=' + createHmac('sha256', webhookSecret).update(canonical, 'utf8').digest('hex')
}

async function createReconciliation(label) {
  const orderId = randomUUID()
  const sellerOrderId = randomUUID()
  const customerId = `synthetic-customer-${label}-${runId}`
  const idempotencyKey = `exception-attempt-${label}-${runId}`
  const attemptResponse = await fetch('http://payments:8080/internal/v1/attempts', {
    method: 'POST',
    headers: {
      'content-type': 'application/json', 'X-Service-Key': paymentsKey, 'X-Moda-Request': '1',
      'Idempotency-Key': idempotencyKey,
    },
    body: JSON.stringify({
      orderId, customerId, idempotencyKey, amountMinor: 12500, currency: 'TRY',
      expiresAt: new Date(Date.now() + 600000).toISOString(),
      sellerSplits: [{ sellerOrderId, sellerId: `synthetic-seller-${label}`, amountMinor: 12500 }],
    }),
  })
  assert.equal(attemptResponse.status, 201)
  const attempt = await attemptResponse.json()

  async function postEvent(outcome, suffix) {
    const event = {
      eventId: `${label}-${suffix}-${runId}`,
      attemptId: attempt.attemptId,
      amountMinor: attempt.amountMinor,
      currency: attempt.currency,
      outcome,
    }
    const response = await fetch('http://payments:8080/internal/v1/events', {
      method: 'POST',
      headers: {
        'content-type': 'application/json', 'X-Service-Key': paymentsKey, 'X-Moda-Request': '1',
        'X-Moda-Payment-Signature': signEvent(event),
      },
      body: JSON.stringify(event),
    })
    return { response, event, body: await response.json() }
  }

  const failure = await postEvent('failed', 'failure')
  assert.equal(failure.response.status, 200)
  assert.equal(failure.body.status, 'processed')
  const lateCapture = await postEvent('captured', 'late-capture')
  assert.equal(lateCapture.response.status, 409)
  assert.equal(lateCapture.body.code, 'late_capture_after_failure')
  const current = await fetch(`http://payments:8080/internal/v1/attempts/${attempt.attemptId}`, {
    headers: { 'X-Service-Key': paymentsKey },
  })
  assert.equal(current.status, 200)
  assert.equal((await current.json()).status, 'reconciliation_required')
  return { attempt, orderId, customerId, sellerOrderId }
}

async function readAudit(correlationId) {
  const result = await paymentsDb.query(`
    SELECT actor_id,actor_type,permission,action,target_type,scope_type,scope_id,
           case_reference,reason_code,outcome,correlation_id,result_count,created_at
    FROM payment_admin_audit_events WHERE correlation_id=$1
  `, [correlationId])
  assert.equal(result.rowCount, 1, 'one Payments-owned audit record is persisted per request')
  assert.ok(safeReasonCodes.has(result.rows[0].reason_code), 'audit reason is always an allowlisted code')
  assert.match(result.rows[0].case_reference, /^[A-Za-z0-9][A-Za-z0-9._-]{1,62}[A-Za-z0-9]$/,
    'audit case references use the opaque ASCII identifier format')
  return result.rows[0]
}

async function readAuditCount(correlationId) {
  const result = await paymentsDb.query(
    'SELECT count(*)::int AS count FROM payment_admin_audit_events WHERE correlation_id=$1',
    [correlationId])
  return result.rows[0].count
}

async function verifyLegacyAuditMigration() {
  const schema = `payment_exception_migration_${randomUUID().replaceAll('-', '')}`
  const migrations = await Promise.all([
    readFile(new URL('./007_payment_exception_reason_codes.sql', import.meta.url), 'utf8'),
    readFile(new URL('./008_admin_order_timeline.sql', import.meta.url), 'utf8'),
    readFile(new URL('./009_admin_audit_search.sql', import.meta.url), 'utf8'),
    readFile(new URL('./010_payment_case_reference_safety.sql', import.meta.url), 'utf8'),
  ])
  await paymentsDb.query('BEGIN')
  try {
    await paymentsDb.query(`CREATE SCHEMA ${schema}`)
    await paymentsDb.query(`SET LOCAL search_path TO ${schema}`)
    await paymentsDb.query(`CREATE TABLE payment_admin_audit_events (
      case_reference varchar(64) NOT NULL,
      reason varchar(400) NOT NULL,
      outcome varchar(16) NOT NULL
    )`)
    await paymentsDb.query(`CREATE TABLE settlement_simulation_audit_events (
      id uuid PRIMARY KEY, actor_id varchar(450) NOT NULL, created_at timestamptz NOT NULL DEFAULT now()
    )`)
    const legacyReference = 'ORDER-4111111111111111'
    const legacyReason = 'customer@example.com card 4111-1111-1111-1111'
    await paymentsDb.query(
      'INSERT INTO payment_admin_audit_events (case_reference,reason,outcome) VALUES ($1,$2,$3)',
      [legacyReference, legacyReason, 'denied'])
    await paymentsDb.query(migrations[0])
    await paymentsDb.query(migrations[1])
    await paymentsDb.query(migrations[2])

    // These rows simulate opaque-format but unsafe references written by the
    // old application after migration 007 and before the privacy fix deploys.
    await paymentsDb.query(`INSERT INTO payment_admin_audit_events (case_reference,reason_code,outcome)
      VALUES ('CASE-4111-1111-1111-1111','late_capture_review','succeeded')`)
    await paymentsDb.query(`INSERT INTO payments_admin_order_timeline_audit_events
      (id,actor_id,actor_type,permission,action,target_type,target_order_id,scope_type,scope_id,
       case_reference,reason_code,outcome,correlation_id,result_count)
      VALUES (gen_random_uuid(),'synthetic-admin','admin','orders.timeline.read','order-timeline-read',
        'order',gen_random_uuid(),'global','*','ORDER_4111_1111_1111_1111',
        'synthetic_order_timeline_review','succeeded','timeline-migration-fixture',1)`)
    await paymentsDb.query(`INSERT INTO payments_admin_audit_search_events
      (id,actor_id,actor_type,permission,action,target_type,scope_type,scope_id,case_reference,
       reason_code,outcome,correlation_id,filter_hash,result_count,page_size)
      VALUES (gen_random_uuid(),'synthetic-admin','admin','payments.audit.read','audit-search',
        'audit-search','global','*','AUDIT.4111.1111.1111.1111','invalid_case_context',
        'denied','search-migration-fixture',repeat('a',64),0,0)`)

    await paymentsDb.query(migrations[3])
    const migrated = await paymentsDb.query(`
      SELECT case_reference,reason_code,to_jsonb(payment_admin_audit_events)::text AS serialized
      FROM payment_admin_audit_events
    `)
    assert.equal(migrated.rowCount, 2)
    const migratedLegacy = migrated.rows.find(row => row.reason_code === 'invalid_reason_code')
    const migratedPost007 = migrated.rows.find(row => row.reason_code === 'late_capture_review')
    assert.equal(migratedLegacy?.case_reference, 'legacy-case',
      'migration 007 removes legacy free-text case references')
    assert.equal(migratedLegacy?.reason_code, 'invalid_reason_code',
      'legacy free-text reasons are replaced by a server-selected code')
    assert.equal(migratedPost007?.case_reference, 'legacy-case',
      'migration 010 scrubs payment references written after migration 007')
    const paymentRows = JSON.stringify(migrated.rows)
    assert.ok(!paymentRows.includes('customer@example.com'))
    assert.ok(!paymentRows.includes('4111-1111-1111-1111'))
    assert.ok(!paymentRows.includes('ORDER-4111111111111111'))

    for (const [table, expectedReason] of [
      ['payments_admin_order_timeline_audit_events', 'synthetic_order_timeline_review'],
      ['payments_admin_audit_search_events', 'invalid_case_context'],
    ]) {
      const migratedAudit = await paymentsDb.query(
        `SELECT case_reference,reason_code FROM ${table}`)
      assert.equal(migratedAudit.rowCount, 1)
      assert.equal(migratedAudit.rows[0].case_reference, 'legacy-case',
        `migration 010 scrubs prior ${table} records before adding its constraint`)
      assert.equal(migratedAudit.rows[0].reason_code, expectedReason)
    }

    for (const [index, reference] of [
      'ORDER-4111-1111-1111-1111', 'ORDER_4111_1111_1111_1111', 'ORDER.4111.1111.1111.1111',
    ].entries()) {
      const savepoint = `unsafe_case_reference_${index}`
      await paymentsDb.query(`SAVEPOINT ${savepoint}`)
      try {
        await assert.rejects(() => paymentsDb.query(`
          INSERT INTO payment_admin_audit_events (case_reference,reason_code,outcome)
          VALUES ($1,'late_capture_review','succeeded')
        `, [reference]), error => error.code === '23514',
        'the upgraded Payments schema rejects separated payment-number-like sequences')
      } finally {
        await paymentsDb.query(`ROLLBACK TO SAVEPOINT ${savepoint}`)
        await paymentsDb.query(`RELEASE SAVEPOINT ${savepoint}`)
      }
    }
    for (const [savepoint, sql, message] of [
      ['unsafe_timeline', `
        INSERT INTO payments_admin_order_timeline_audit_events
          (id,actor_id,actor_type,permission,action,target_type,target_order_id,scope_type,scope_id,
           case_reference,reason_code,outcome,correlation_id,result_count)
        VALUES (gen_random_uuid(),'synthetic-admin','admin','orders.timeline.read','order-timeline-read',
          'order',gen_random_uuid(),'global','*','ORDER-4111-1111-1111-1111',
          'synthetic_order_timeline_review','succeeded','unsafe-timeline-fixture',1)`,
      'timeline audit rows reject payment-number-like references'],
      ['unsafe_search', `
        INSERT INTO payments_admin_audit_search_events
          (id,actor_id,actor_type,permission,action,target_type,scope_type,scope_id,case_reference,
           reason_code,outcome,correlation_id,filter_hash,result_count,page_size)
        VALUES (gen_random_uuid(),'synthetic-admin','admin','payments.audit.read','audit-search',
          'audit-search','global','*','AUDIT_4111_1111_1111_1111','invalid_case_context',
          'denied','unsafe-search-fixture',repeat('a',64),0,0)`,
      'audit-search rows reject payment-number-like references'],
    ]) {
      await paymentsDb.query(`SAVEPOINT ${savepoint}`)
      try {
        await assert.rejects(() => paymentsDb.query(sql), error => error.code === '23514', message)
      } finally {
        await paymentsDb.query(`ROLLBACK TO SAVEPOINT ${savepoint}`)
        await paymentsDb.query(`RELEASE SAVEPOINT ${savepoint}`)
      }
    }

    for (const [savepoint, sql, table] of [
      ['payment_timeline_immutable', `UPDATE payments_admin_order_timeline_audit_events
        SET case_reference='safe-case' WHERE correlation_id='timeline-migration-fixture'`,
      'payments_admin_order_timeline_audit_events'],
      ['payment_search_immutable', `UPDATE payments_admin_audit_search_events
        SET case_reference='safe-case' WHERE correlation_id='search-migration-fixture'`,
      'payments_admin_audit_search_events'],
    ]) {
      await paymentsDb.query(`SAVEPOINT ${savepoint}`)
      try {
        await assert.rejects(() => paymentsDb.query(sql), error => error.code === '23514',
          `${table} append-only trigger is restored after migration 010`)
      } finally {
        await paymentsDb.query(`ROLLBACK TO SAVEPOINT ${savepoint}`)
        await paymentsDb.query(`RELEASE SAVEPOINT ${savepoint}`)
      }
    }
  } finally {
    await paymentsDb.query('ROLLBACK')
  }
}

async function verifyServiceCaseReferenceMigration(db, label, migrationFile, tables, immutableTriggers) {
  const schema = `${label}_${randomUUID().replaceAll('-', '')}`
  const migration = await readFile(new URL(`./${migrationFile}`, import.meta.url), 'utf8')
  await db.query('BEGIN')
  try {
    await db.query(`CREATE SCHEMA ${schema}`)
    await db.query(`SET LOCAL search_path TO ${schema}`)
    await db.query(`CREATE FUNCTION prevent_audit_mutation() RETURNS trigger LANGUAGE plpgsql AS $$
      BEGIN RAISE EXCEPTION 'audit events are append-only' USING ERRCODE='23514'; END;
    $$`)

    for (const table of tables) {
      await db.query(`CREATE TABLE ${table} (
        case_reference varchar(64) NOT NULL
          CHECK (case_reference ~ '^[A-Za-z0-9][A-Za-z0-9._-]{1,62}[A-Za-z0-9]$')
      )`)
      if (immutableTriggers[table]) {
        await db.query(`CREATE TRIGGER ${immutableTriggers[table]} BEFORE UPDATE OR DELETE ON ${table}
          FOR EACH ROW EXECUTE FUNCTION prevent_audit_mutation()`)
      }
      await db.query(`INSERT INTO ${table} (case_reference) VALUES
        ('ORDER-4111-1111-1111-1111'), ('ORDER_4111_1111_1111_1111'),
        ('ORDER.4111.1111.1111.1111')`)
    }

    await db.query(migration)
    for (const table of tables) {
      const rows = await db.query(`SELECT case_reference FROM ${table}`)
      assert.deepEqual(rows.rows.map(row => row.case_reference), ['legacy-case', 'legacy-case', 'legacy-case'],
        `${migrationFile} scrubs historical card-like references from ${table}`)
      const savepoint = `reject_${table}`
      await db.query(`SAVEPOINT ${savepoint}`)
      try {
        await assert.rejects(() => db.query(`INSERT INTO ${table} (case_reference)
          VALUES ('CASE-4111-1111-1111-1111')`), error => error.code === '23514',
        `${table} rejects new payment-number-like references`)
      } finally {
        await db.query(`ROLLBACK TO SAVEPOINT ${savepoint}`)
        await db.query(`RELEASE SAVEPOINT ${savepoint}`)
      }

      if (immutableTriggers[table]) {
        const updateSavepoint = `immutable_${table}`
        await db.query(`SAVEPOINT ${updateSavepoint}`)
        try {
          await assert.rejects(() => db.query(`UPDATE ${table} SET case_reference='safe-case'`),
            error => error.code === '23514', `${table} append-only trigger is restored after migration`)
        } finally {
          await db.query(`ROLLBACK TO SAVEPOINT ${updateSavepoint}`)
          await db.query(`RELEASE SAVEPOINT ${updateSavepoint}`)
        }
      }
    }
  } finally {
    await db.query('ROLLBACK')
  }
}

async function verifyAllServiceCaseReferenceMigrations() {
  await verifyServiceCaseReferenceMigration(checkoutDb, 'checkout_case',
    '007_admin_case_reference_safety.sql', ['checkout_admin_order_timeline_audit_events'],
    { checkout_admin_order_timeline_audit_events: 'checkout_admin_order_timeline_audit_immutable' })
  await verifyServiceCaseReferenceMigration(fulfillmentDb, 'fulfillment_case',
    '005_admin_case_reference_safety.sql', [
      'fulfillment_admin_audit_events',
      'fulfillment_admin_order_timeline_audit_events',
      'fulfillment_admin_audit_search_events',
    ], {
      fulfillment_admin_order_timeline_audit_events: 'fulfillment_admin_order_timeline_audit_immutable',
      fulfillment_admin_audit_search_events: 'fulfillment_admin_audit_search_events_immutable',
    })
}

async function verifyIdentityCaseReferenceMigration() {
  const schema = `identity_case_${randomUUID().replaceAll('-', '')}`
  const migration = await readFile(new URL('./014_admin_case_reference_safety.sql', import.meta.url), 'utf8')
  await identityDb.query('BEGIN')
  try {
    await identityDb.query(`CREATE SCHEMA ${schema}`)
    await identityDb.query(`SET LOCAL search_path TO ${schema}`)
    await identityDb.query(`CREATE TABLE mfa_recovery_requests ("CaseReference" varchar(64) NOT NULL)`)
    await identityDb.query(`CREATE TABLE admin_audit_events (
      "Action" varchar(64) NOT NULL, "Reason" varchar(500)
    )`)
    await identityDb.query(`CREATE TABLE mfa_audit_events ("Reason" varchar(500))`)
    await identityDb.query(`INSERT INTO mfa_recovery_requests ("CaseReference")
      VALUES ('ORDER-4111-1111-1111-1111')`)
    await identityDb.query(`INSERT INTO admin_audit_events ("Action","Reason") VALUES
      ('customer-search','case:ORDER-4111-1111-1111-1111; customer support review'),
      ('mfa-recovery-completed','case=ORDER_4111_1111_1111_1111; method=existing_account_records; verification=EVIDENCE-411111111111; reason=owner verified'),
      ('mfa-recovery-completion-denied','CASE-4111-1111-1111-1111'),
      ('mfa-recovery-owner-notified','ORDER.4111.1111.1111.1111')`)
    await identityDb.query(`INSERT INTO mfa_audit_events ("Reason") VALUES
      ('case=ORDER.4111.1111.1111.1111; method=existing_account_records; verification=EVIDENCE-411111111111; reason=owner verified')`)

    await identityDb.query(migration)
    const recovery = await identityDb.query('SELECT "CaseReference" FROM mfa_recovery_requests')
    assert.equal(recovery.rows[0]?.CaseReference, 'missing-case',
      'Identity migration scrubs unsafe structured MFA recovery case references')
    const adminReasons = await identityDb.query('SELECT "Action","Reason" FROM admin_audit_events ORDER BY "Action"')
    assert.equal(adminReasons.rowCount, 4)
    const unsafeCaseReferences = [
      'ORDER-4111-1111-1111-1111',
      'ORDER_4111_1111_1111_1111',
      'ORDER.4111.1111.1111.1111',
      'CASE-4111-1111-1111-1111',
    ]
    assert.ok(adminReasons.rows.every(row => unsafeCaseReferences.every(reference => !row.Reason?.includes(reference))),
      'Identity migration scrubs historic case references from Admin audit reasons')
    assert.ok(adminReasons.rows.find(row => row.Action === 'customer-search')?.Reason?.startsWith('case:missing-case;'))
    assert.ok(adminReasons.rows.find(row => row.Action === 'mfa-recovery-completed')?.Reason?.startsWith('case=missing-case;'))
    assert.equal(adminReasons.rows.find(row => row.Action === 'mfa-recovery-owner-notified')?.Reason, 'missing-case',
      'Identity migration scrubs raw MFA owner-notification audit references')
    assert.equal(adminReasons.rows.find(row => row.Action === 'mfa-recovery-completion-denied')?.Reason, 'missing-case',
      'Identity migration scrubs raw denied MFA completion audit references')
    const mfaReasons = await identityDb.query('SELECT "Reason" FROM mfa_audit_events')
    assert.equal(mfaReasons.rows[0]?.Reason,
      'case=missing-case; method=existing_account_records; verification=EVIDENCE-411111111111; reason=owner verified',
      'Identity migration preserves MFA evidence references and reason suffixes')

    for (const [index, unsafeCaseReference] of [
      'CASE-4111-1111-1111-1111',
      'CASE.4111.1111.1111.1111',
      'CASE_4111_1111_1111_1111',
    ].entries()) {
      const savepoint = `identity_unsafe_reference_${index}`
      await identityDb.query(`SAVEPOINT ${savepoint}`)
      try {
        await assert.rejects(() => identityDb.query(`INSERT INTO mfa_recovery_requests ("CaseReference")
          VALUES ($1)`, [unsafeCaseReference]), error => error.code === '23514',
        'Identity database rejects new payment-number-like MFA recovery references')
      } finally {
        await identityDb.query(`ROLLBACK TO SAVEPOINT ${savepoint}`)
        await identityDb.query(`RELEASE SAVEPOINT ${savepoint}`)
      }
    }
  } finally {
    await identityDb.query('ROLLBACK')
  }
}

try {
  await Promise.all([
    paymentsDb.connect().then(() => { paymentsDbConnected = true }),
    checkoutDb.connect().then(() => { checkoutDbConnected = true }),
    fulfillmentDb.connect().then(() => { fulfillmentDbConnected = true }),
    identityDb.connect().then(() => { identityDbConnected = true }),
  ])
  await verifyLegacyAuditMigration()
  await verifyAllServiceCaseReferenceMigrations()
  await verifyIdentityCaseReferenceMigration()
  const auditColumns = await paymentsDb.query(`
    SELECT column_name, data_type, character_maximum_length
    FROM information_schema.columns
    WHERE table_schema=current_schema() AND table_name='payment_admin_audit_events'
  `)
  const auditColumnMap = new Map(auditColumns.rows.map(row => [row.column_name, row]))
  assert.equal(auditColumnMap.has('reason'), false, 'migration 007 removes persisted free-text reason')
  assert.equal(auditColumnMap.get('reason_code')?.character_maximum_length, 64,
    'migration 007 stores a bounded reason code')
  const auditConstraints = await paymentsDb.query(`
    SELECT conname, pg_get_constraintdef(oid) AS definition
    FROM pg_constraint WHERE conrelid='payment_admin_audit_events'::regclass
  `)
  const caseConstraint = auditConstraints.rows.find(row => row.conname === 'payment_admin_audit_events_case_reference_format_check')
  const noLongDigitsConstraint = auditConstraints.rows.find(row =>
    row.conname === 'payment_admin_audit_no_payment_number_check')
  const reasonConstraint = auditConstraints.rows.find(row => row.conname === 'payment_admin_audit_events_reason_code_outcome_check')
  assert.match(caseConstraint?.definition || '', /A-Za-z0-9/,
    'migration 007 installs the opaque ASCII case reference constraint')
  assert.match(noLongDigitsConstraint?.definition || '', /\[0-9\].*11/,
    'migration 010 prevents card-like digit sequences in new payment exception audit rows')
  for (const [table, name] of [
    ['payments_admin_order_timeline_audit_events', 'payments_admin_timeline_no_payment_number_check'],
    ['payments_admin_audit_search_events', 'payments_admin_search_no_payment_number_check'],
  ]) {
    const result = await paymentsDb.query(`
      SELECT pg_get_constraintdef(oid) AS definition FROM pg_constraint
      WHERE conrelid=$1::regclass AND conname=$2
    `, [table, name])
    assert.match(result.rows[0]?.definition || '', /\[0-9\].*11/,
      `migration 010 prevents payment-number-like references in ${table}`)
  }
  assert.match(reasonConstraint?.definition || '', /late_capture_review/,
    'migration 007 installs the reason/outcome allowlist')
  await signInApi(admin, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local', headers)
  await signInApi(operator, 'operator', process.env.MODA_OPERATOR_PASSWORD || 'operator-local', headers)
  await signInApi(seller, 'deniz', process.env.MODA_DENIZ_PASSWORD || 'deniz-local', headers)
  const adminSession = await (await admin.get('/api/v1/auth/session', { headers })).json()
  const operatorSession = await (await operator.get('/api/v1/auth/session', { headers })).json()
  const sellerSession = await (await seller.get('/api/v1/auth/session', { headers })).json()
  assert.equal(adminSession.role, 'Admin')
  assert.equal(operatorSession.role, 'Admin')
  assert.equal(sellerSession.role, 'Seller')
  assert.ok(adminSession.adminGrants?.some(grant => grant.capability === capability &&
    grant.scopeType === 'global' && grant.scopeId === '*'), 'the bootstrap Admin can use the read-only route')
  operatorId = operatorSession.id
  assert.ok(operatorId)
  assert.ok(!operatorSession.adminGrants?.some(grant => grant.capability === capability),
    'the operator begins without the payment exception read grant')

  const exceptions = [await createReconciliation('first'), await createReconciliation('second')]

  const sharedKeyForgeryHeaders = { 'X-Service-Key': paymentsKey, 'X-Moda-Request': '1',
    'X-Moda-Admin-Id': adminSession.id, 'X-Moda-Admin-Actor-Type': 'admin',
    'X-Moda-Admin-Capability': capability }
  const sharedKeyExceptionRead = await fetch('http://payments:8080/internal/v1/admin/payment-exceptions', {
    headers: sharedKeyForgeryHeaders,
  })
  assert.equal(sharedKeyExceptionRead.status, 401,
    'the shared Payments key and forged Admin headers cannot read the exception queue')
  const wrongGatewayKeyQueueRead = await fetch('http://payments:8080/internal/v1/admin/payment-exceptions', {
    headers: { ...sharedKeyForgeryHeaders, 'X-Moda-Payments-Admin-Key': paymentsKey },
  })
  assert.equal(wrongGatewayKeyQueueRead.status, 401,
    'the shared Payments key is rejected when supplied as the separate Admin gateway credential')
  const settlementInternal = 'http://payments:8080/internal/v1/admin/settlement-simulation/runs'
  const sharedKeySettlementRead = await fetch(`${settlementInternal}/2026-12-07/2026-12-13`, {
    headers: { ...sharedKeyForgeryHeaders, 'X-Moda-Admin-Capability': 'payments.settlements.simulate' },
  })
  assert.equal(sharedKeySettlementRead.status, 401,
    'the shared Payments key and forged Admin headers cannot read settlement reports')
  const wrongGatewayKeySettlementRead = await fetch(`${settlementInternal}/2026-12-07/2026-12-13`, {
    headers: { ...sharedKeyForgeryHeaders, 'X-Moda-Admin-Capability': 'payments.settlements.simulate',
      'X-Moda-Payments-Admin-Key': paymentsKey },
  })
  assert.equal(wrongGatewayKeySettlementRead.status, 401,
    'the shared Payments key is rejected for the settlement Admin read route too')
  const sharedKeySettlementRun = await fetch(settlementInternal, {
    method: 'POST',
    headers: { ...sharedKeyForgeryHeaders, 'X-Moda-Admin-Capability': 'payments.settlements.simulate',
      'content-type': 'application/json' },
    body: JSON.stringify({ startDate: '2026-12-07', endDate: '2026-12-13' }),
  })
  assert.equal(sharedKeySettlementRun.status, 401,
    'the shared Payments key and forged Admin headers cannot start settlement simulations')
  const wrongGatewaySettlementRun = await fetch(settlementInternal, {
    method: 'POST',
    headers: { ...sharedKeyForgeryHeaders, 'X-Moda-Admin-Capability': 'payments.settlements.simulate',
      'X-Moda-Payments-Admin-Key': paymentsKey, 'content-type': 'application/json' },
    body: JSON.stringify({ startDate: '2026-12-07', endDate: '2026-12-13' }),
  })
  assert.equal(wrongGatewaySettlementRun.status, 401,
    'the shared Payments key is rejected as the gateway credential for settlement simulations')

  const invalidAdminCase = await operator.get(route, { headers: {
    ...headers,
    'X-Moda-Case-Reference': 'Case-PII@example.com',
    'X-Moda-Reason-Code': piiReason,
    'X-Moda-Case-Reason': piiReason,
  } })
  assert.equal(invalidAdminCase.status(), 400, 'invalid Admin case and reason input are denied')

  const invalidAdminReason = await operator.get(route, { headers: {
    ...headers,
    'X-Moda-Case-Reference': caseReference,
    'X-Moda-Reason-Code': piiReason,
    'X-Moda-Case-Reason': piiReason,
  } })
  assert.equal(invalidAdminReason.status(), 400, 'unrecognized reason codes are denied')

  const operatorDenied = await operator.get(route, { headers: caseHeaders })
  assert.equal(operatorDenied.status(), 403, 'an Admin without the global read grant is denied')
  const operatorDenials = []
  for (let index = 3; index < 10; index++) {
    const denied = await operator.get(route, { headers: {
      ...caseHeaders,
      'X-Forwarded-For': `198.51.100.${index}`,
    } })
    assert.equal(denied.status(), 403, `grantless Admin denial ${index + 1} remains audited below the limit`)
    operatorDenials.push(denied)
  }
  const throttled = await operator.get(route, { headers: {
    ...caseHeaders, 'X-Forwarded-For': '203.0.113.200',
  } })
  assert.equal(throttled.status(), 429,
    'the eleventh grantless Admin read is limited by verified account ID, despite forged X-Forwarded-For')
  assert.equal(await readAuditCount(throttled.headers()['x-correlation-id']), 0,
    'a throttled attempt does not create an additional Payments audit write')

  const invalidAdminCaseAudit = await readAudit(invalidAdminCase.headers()['x-correlation-id'])
  assert.equal(invalidAdminCaseAudit.case_reference, 'missing-case')
  assert.equal(invalidAdminCaseAudit.reason_code, 'invalid_case_context')
  assert.ok(!JSON.stringify(invalidAdminCaseAudit).includes(piiReason), 'untrusted case and reason text are not persisted')
  const invalidAdminReasonAudit = await readAudit(invalidAdminReason.headers()['x-correlation-id'])
  assert.equal(invalidAdminReasonAudit.case_reference, caseReference)
  assert.equal(invalidAdminReasonAudit.reason_code, 'invalid_reason_code')
  assert.ok(!JSON.stringify(invalidAdminReasonAudit).includes(piiReason), 'untrusted reason text is not persisted')

  const operatorDeniedAudit = await readAudit(operatorDenied.headers()['x-correlation-id'])
  assert.equal(operatorDeniedAudit.actor_id, operatorId)
  assert.equal(operatorDeniedAudit.actor_type, 'admin')
  assert.equal(operatorDeniedAudit.permission, capability)
  assert.equal(operatorDeniedAudit.scope_type, 'global')
  assert.equal(operatorDeniedAudit.scope_id, '*')
  assert.equal(operatorDeniedAudit.case_reference, caseReference)
  assert.equal(operatorDeniedAudit.reason_code, 'denied_role_or_grant')
  assert.equal(operatorDeniedAudit.outcome, 'denied')
  assert.equal(operatorDeniedAudit.result_count, 0)
  for (let index = 0; index < operatorDenials.length; index++) {
    const audit = await readAudit(operatorDenials[index].headers()['x-correlation-id'])
    assert.equal(audit.actor_id, operatorId)
    assert.equal(audit.reason_code, 'denied_role_or_grant')
  }

  const forgedSellerRequest = await seller.get(route, { headers: {
    ...caseHeaders,
    'X-Moda-Case-Reason': piiReason,
    'X-Moda-Admin-Id': adminSession.id,
    'X-Moda-Admin-Actor-Type': 'admin',
    'X-Moda-Admin-Capability': capability,
    'X-Service-Key': paymentsKey,
  } })
  assert.equal(forgedSellerRequest.status(), 403, 'caller-supplied Admin and service headers do not grant access')
  const sellerDeniedAudit = await readAudit(forgedSellerRequest.headers()['x-correlation-id'])
  assert.equal(sellerSession.id, sellerSession.sellerId, 'seller session id is the boutique ID')
  assert.equal(sellerDeniedAudit.actor_id, sellerSession.subjectId, 'the gateway audits the verified seller identity')
  assert.equal(sellerDeniedAudit.actor_type, 'seller')
  assert.equal(sellerDeniedAudit.outcome, 'denied')
  assert.equal(sellerDeniedAudit.reason_code, 'denied_role_or_grant', 'a denied Seller receives a server-selected generic code')
  assert.equal(sellerDeniedAudit.case_reference, caseReference)
  assert.ok(!JSON.stringify(sellerDeniedAudit).includes(piiReason), 'denied Seller free text is ignored')

  const anonymousDenied = await anonymous.get(route, { headers })
  assert.equal(anonymousDenied.status(), 401)
  assert.equal(await readAuditCount(anonymousDenied.headers()['x-correlation-id']), 0,
    'anonymous requests are rejected before Payments and cannot create audit writes')

  const granted = await admin.put(`/api/v1/admin/accounts/${operatorId}/grants`, {
    headers,
    data: { changes: [{ capability, scopeType: 'global', scopeId: '*', granted: true,
      reason: 'Review synthetic payment exceptions in the local simulator' }] },
  })
  assert.equal(granted.status(), 204, 'grant only the separate global read capability')
  capabilityGranted = true
  const refreshedSession = await (await operator.get('/api/v1/auth/session', { headers })).json()
  assert.ok(refreshedSession.adminGrants.some(grant => grant.capability === capability &&
    grant.scopeType === 'global' && grant.scopeId === '*'))

  const firstPageResponse = await admin.get(route, {
    params: { limit: 1 }, headers: caseHeaders,
  })
  assert.equal(firstPageResponse.status(), 200)
  const firstPage = await firstPageResponse.json()
  assert.equal(firstPage.items.length, 1)
  assert.ok(firstPage.nextCursor, 'a bounded page returns a cursor when another exception exists')
  const firstPageAudit = await readAudit(firstPageResponse.headers()['x-correlation-id'])
  assert.equal(firstPageAudit.actor_id, adminSession.subjectId)
  assert.equal(firstPageAudit.permission, capability)
  assert.equal(firstPageAudit.scope_type, 'global')
  assert.equal(firstPageAudit.scope_id, '*')
  assert.equal(firstPageAudit.case_reference, caseReference)
  assert.equal(firstPageAudit.reason_code, reasonCode)
  assert.equal(firstPageAudit.outcome, 'succeeded')
  assert.equal(firstPageAudit.result_count, 1)

  const secondPageResponse = await admin.get(route, {
    params: { limit: 1, cursor: firstPage.nextCursor }, headers: caseHeaders,
  })
  assert.equal(secondPageResponse.status(), 200)
  const secondPage = await secondPageResponse.json()
  assert.equal(secondPage.items.length, 1)
  assert.deepEqual(new Set([...firstPage.items, ...secondPage.items].map(item => item.attemptId)),
    new Set(exceptions.map(value => value.attempt.attemptId)), 'the deterministic cursor returns both new fixtures once')
  const secondPageAudit = await readAudit(secondPageResponse.headers()['x-correlation-id'])
  assert.equal(secondPageAudit.outcome, 'succeeded')
  assert.equal(secondPageAudit.result_count, 1)

  const serialized = JSON.stringify([...firstPage.items, ...secondPage.items])
  assert.ok(!serialized.includes(exceptions[0].customerId), 'the queue omits customer identity')
  assert.ok(!serialized.includes(exceptions[1].customerId), 'the queue omits customer identity from later pages')
  assert.ok(!serialized.includes('sellerSplits') && !serialized.includes('sellerId'),
    'the queue omits seller splits and seller identity')
  for (const item of [...firstPage.items, ...secondPage.items]) {
    assert.equal(item.provider, 'local_simulator')
    assert.equal(item.status, 'reconciliation_required')
    assert.equal(Object.hasOwn(item, 'customerId'), false)
    assert.equal(Object.hasOwn(item, 'sellerSplits'), false)
    assert.equal(Object.hasOwn(item, 'sellerId'), false)
  }

  const invalidLimit = await admin.get(route, { params: { limit: 51 }, headers: caseHeaders })
  assert.equal(invalidLimit.status(), 400)
  const invalidLimitAudit = await readAudit(invalidLimit.headers()['x-correlation-id'])
  assert.equal(invalidLimitAudit.outcome, 'denied', 'invalid pagination attempts are also audited')
  assert.equal(invalidLimitAudit.reason_code, 'invalid_pagination')

  const invalidTextLimit = await admin.get(route, { params: { limit: 'not-a-number' }, headers: caseHeaders })
  assert.equal(invalidTextLimit.status(), 400, 'raw pagination text is parsed by Payments')
  const invalidTextAudit = await readAudit(invalidTextLimit.headers()['x-correlation-id'])
  assert.equal(invalidTextAudit.outcome, 'denied')
  assert.equal(invalidTextAudit.reason_code, 'invalid_pagination')
  const duplicateLimit = await admin.get(`${route}?limit=1&limit=2`, { headers: caseHeaders })
  assert.equal(duplicateLimit.status(), 400, 'duplicate limit values are rejected after reaching Payments')
  const duplicateLimitAudit = await readAudit(duplicateLimit.headers()['x-correlation-id'])
  assert.equal(duplicateLimitAudit.outcome, 'denied')
  assert.equal(duplicateLimitAudit.reason_code, 'invalid_pagination')
  const overflowLimit = await admin.get(`${route}?limit=999999999999999999999999999999`, { headers: caseHeaders })
  assert.equal(overflowLimit.status(), 400, 'integer overflow is rejected and denied-audited')
  const overflowLimitAudit = await readAudit(overflowLimit.headers()['x-correlation-id'])
  assert.equal(overflowLimitAudit.outcome, 'denied')
  assert.equal(overflowLimitAudit.reason_code, 'invalid_pagination')

  for (const [separator, cardLikeCase] of [
    ['hyphen', 'ORDER-4111-1111-1111-1111'],
    ['underscore', 'ORDER_4111_1111_1111_1111'],
    ['period', 'ORDER.4111.1111.1111.1111'],
  ]) {
    const rejectedCardLikeCase = await admin.get(route, { headers: {
      ...headers, 'X-Moda-Case-Reference': cardLikeCase, 'X-Moda-Reason-Code': reasonCode,
    } })
    assert.equal(rejectedCardLikeCase.status(), 400,
      `the API rejects payment-data-like digits separated with ${separator}s`)
    const rejectedCardLikeCaseAudit = await readAudit(rejectedCardLikeCase.headers()['x-correlation-id'])
    assert.equal(rejectedCardLikeCaseAudit.case_reference, 'missing-case')
    assert.equal(rejectedCardLikeCaseAudit.reason_code, 'invalid_case_context')
    assert.ok(!JSON.stringify(rejectedCardLikeCaseAudit).includes('4111'),
      'a rejected card-like case reference is not persisted in the audit')
  }

  const page = await browser.newPage({ baseURL, viewport: { width: 320, height: 844 }, isMobile: true, hasTouch: true })
  try {
    await signInPage(page, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local')
    await page.goto('/admin', { waitUntil: 'domcontentloaded' })
    const workspace = page.locator('.admin-payment-exceptions')
    await workspace.getByRole('heading', { name: 'Payment review queue', exact: true }).waitFor()
    await workspace.getByText('LOCAL SIMULATOR · READ ONLY', { exact: true }).waitFor()
    const caseReferenceInput = workspace.getByLabel('Support case reference')
    await caseReferenceInput.fill('CASE-4111-1111-1111-1111')
    assert.equal(await caseReferenceInput.evaluate(input => input.validity.valid), false,
      'the Admin form prevents submission of a formatted payment-data-like number')
    await caseReferenceInput.fill(`CASE-UI-${runId}`)
    await workspace.getByLabel('Review reason code').selectOption('late_capture_review')
    await workspace.getByText(
      'Use an opaque case reference; do not include customer or payment data. Sequences of 12 or more digits are rejected, even with separators.',
      { exact: true }).waitFor()
    const queueResponsePromise = page.waitForResponse(response =>
      new URL(response.url()).pathname === '/api/v1/admin/payment-exceptions' &&
      response.request().method() === 'GET')
    await workspace.getByRole('button', { name: 'Load records', exact: true }).click()
    const queueResponse = await queueResponsePromise
    assert.equal(queueResponse.status(), 200, 'the granted Admin route succeeds before checking the returned records')
    const returnedPage = await queueResponse.json()
    const returnedIds = new Set(returnedPage.items.map(item => item.attemptId))
    for (const exception of exceptions) {
      assert.ok(returnedIds.has(exception.attempt.attemptId), 'the page includes each synthetic exception fixture')
      await workspace.getByText(exception.attempt.attemptId, { exact: true }).waitFor()
    }
    assert.ok(await workspace.getByRole('note').textContent().then(value => value?.includes('cannot move money')))
    assert.equal(await workspace.getByRole('button', { name: /capture|refund|payout|release/i }).count(), 0,
      'the exception queue exposes no payment mutation actions')
    for (const viewport of [
      { width: 320, height: 844 },
      { width: 768, height: 1024 },
      { width: 1440, height: 900 },
    ]) {
      await page.setViewportSize({ width: viewport.width, height: viewport.height })
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1),
        `Admin payment exception list fits ${viewport.width}px without horizontal scrolling`)
    }
  } finally { await page.close() }

  console.log('Verified Payments-owned read-only local exception queue, scoped authorization, audit, paging and responsive Admin views:', runId)
} finally {
  if (capabilityGranted && operatorId) {
    const revoked = await admin.put(`/api/v1/admin/accounts/${operatorId}/grants`, {
      headers,
      data: { changes: [{ capability, scopeType: 'global', scopeId: '*', granted: false,
        reason: 'Revoke the temporary payment exception read grant' }] },
    })
    assert.equal(revoked.status(), 204)
  }
  const cleanup = [admin.dispose(), operator.dispose(), seller.dispose(), anonymous.dispose(), browser.close()]
  if (paymentsDbConnected) cleanup.push(paymentsDb.end())
  if (checkoutDbConnected) cleanup.push(checkoutDb.end())
  if (fulfillmentDbConnected) cleanup.push(fulfillmentDb.end())
  if (identityDbConnected) cleanup.push(identityDb.end())
  await Promise.all(cleanup)
}
