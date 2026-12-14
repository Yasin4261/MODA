import assert from 'node:assert/strict'
import { randomUUID } from 'node:crypto'
import { readFile } from 'node:fs/promises'
import { chromium, request as playwrightRequest } from 'playwright'
import pg from 'pg'
import { signInApi, signInPage } from './mfa.mjs'

const baseURL = 'http://storefront'
const marker = { 'X-Moda-Request': '1' }
const runId = `service-audit-${Date.now().toString(36)}-${randomUUID().slice(0, 8)}`
const caseReference = `CASE-${runId}`
const reasonCode = 'admin_audit_search_review'
const fulfillmentState = JSON.parse(await readFile('/teststate/pilot-restart.json', 'utf8'))
const searchWindow = {
  from: new Date(Date.now() - 10 * 60_000).toISOString(),
  until: new Date(Date.now() + 60_000).toISOString(),
}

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
const anonymous = await playwrightRequest.newContext({ baseURL })
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })
let adminId
let operatorId
let ui

const paymentFilters = { action: 'payment-exception-list-read', targetType: 'payment-exception-list' }
const fulfillmentFilters = { action: 'return-request-list-read', targetType: 'return-request-list' }

function queryParams(filters = paymentFilters, cursor = undefined, extra = {}) {
  return {
    actorUserId: operatorId,
    ...filters,
    outcome: 'succeeded',
    ...searchWindow,
    limit: '25',
    ...extra,
    ...(cursor ? { cursor } : {}),
  }
}

async function seedServiceEvents() {
  await paymentsDb.query(`INSERT INTO payment_admin_audit_events
    (id,actor_id,actor_type,permission,action,target_type,scope_type,scope_id,case_reference,
     reason_code,outcome,correlation_id,result_count,created_at)
    SELECT gen_random_uuid(),$1,'admin','payments.reconciliation.read','payment-exception-list-read',
      'payment-exception-list','global','*',$2,'late_capture_review','succeeded',$3 || '-' || n,1,
      clock_timestamp()-make_interval(secs => n::double precision)
    FROM generate_series(1,40) AS series(n)`, [operatorId, caseReference, runId])
  await fulfillmentDb.query(`INSERT INTO fulfillment_admin_audit_events
    (id,actor_id,actor_type,permission,action,target_type,scope_type,scope_id,case_reference,
     reason_code,outcome,correlation_id,result_count,created_at)
    SELECT gen_random_uuid(),$1,'admin','fulfillment.returns.read','return-request-list-read',
      'return-request-list','global','*',$2,'synthetic_return_review','succeeded',$3 || '-' || n,1,
      clock_timestamp()-make_interval(secs => n::double precision)
    FROM generate_series(1,40) AS series(n)`, [operatorId, caseReference, runId])
}

async function readSearchAudit(db, table, correlationId) {
  const result = await db.query(`SELECT actor_id,actor_type,permission,action,target_type,scope_type,
    scope_id,case_reference,reason_code,outcome,correlation_id,filter_hash,result_count,page_size
    FROM ${table} WHERE correlation_id=$1`, [correlationId])
  return result.rows
}

async function assertNewSearchWasAudited(db, table, response, capability, expectedOutcome, expectedReason) {
  const correlationId = response.headers()['x-correlation-id']
  assert.match(correlationId || '', /^[0-9a-f]{32}$/, 'the gateway returns its correlation identifier')
  const rows = await readSearchAudit(db, table, correlationId)
  assert.equal(rows.length, 1, 'the owning service persists one search-access audit')
  const row = rows[0]
  assert.equal(row.permission, capability)
  assert.equal(row.action, 'audit-search')
  assert.equal(row.target_type, 'audit-search')
  assert.equal(row.actor_id, expectedOutcome === 'denied' && row.actor_type === 'customer'
    ? customerActorId : operatorId)
  assert.equal(row.case_reference, caseReference)
  assert.equal(row.outcome, expectedOutcome)
  assert.equal(row.reason_code, expectedReason)
  assert.equal(row.result_count, expectedOutcome === 'succeeded' ? 25 : 0)
  if (expectedOutcome === 'succeeded') assert.match(row.filter_hash, /^[a-f0-9]{64}$/)
  return row
}

let customerActorId = ''

try {
  await Promise.all([paymentsDb.connect(), fulfillmentDb.connect()])
  await signInApi(admin, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local', marker)
  await signInApi(operator, 'operator', process.env.MODA_OPERATOR_PASSWORD || 'operator-local', marker)
  await signInApi(customer, fulfillmentState.fulfillment.customerEmail,
    process.env.MODA_FULFILLMENT_CUSTOMER_PASSWORD || 'Local-fulfillment-customer-1!', marker)
  const [adminSession, operatorSession, customerSession] = await Promise.all([
    admin.get('/api/v1/auth/session', { headers: marker }).then(response => response.json()),
    operator.get('/api/v1/auth/session', { headers: marker }).then(response => response.json()),
    customer.get('/api/v1/auth/session', { headers: marker }).then(response => response.json()),
  ])
  adminId = adminSession.id
  operatorId = operatorSession.id
  customerActorId = customerSession.subjectId
  assert.equal(adminSession.role, 'Admin')
  assert.equal(operatorSession.role, 'Admin')
  assert.equal(customerSession.role, 'Customer')
  assert.match(operatorId, /^(?:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{32})$/i,
    'Identity Admin user IDs use GUID D or N format')
  assert.ok(!operatorSession.adminGrants?.some(grant => grant.capability === 'payments.audit.read'),
    'a regular Admin starts without the Payments audit grant')
  assert.ok(!operatorSession.adminGrants?.some(grant => grant.capability === 'fulfillment.audit.read'),
    'a regular Admin starts without the Fulfillment audit grant')

  const paymentRoute = '/api/v1/admin/payments/audit-events'
  const fulfillmentRoute = '/api/v1/admin/fulfillment/audit-events'
  const searchHeaders = { ...marker, 'X-Moda-Case-Reference': caseReference, 'X-Moda-Reason-Code': reasonCode }
  const deniedPayment = await operator.get(paymentRoute, { headers: searchHeaders, params: queryParams() })
  assert.equal(deniedPayment.status(), 403, 'a regular Admin without the service grant is denied')
  await assertNewSearchWasAudited(paymentsDb, 'payments_admin_audit_search_events', deniedPayment,
    'payments.audit.read', 'denied', 'denied_role_or_grant')
  const deniedFulfillment = await operator.get(fulfillmentRoute, { headers: searchHeaders,
    params: queryParams(fulfillmentFilters) })
  assert.equal(deniedFulfillment.status(), 403, 'the distinct Fulfillment grant is also required')
  await assertNewSearchWasAudited(fulfillmentDb, 'fulfillment_admin_audit_search_events', deniedFulfillment,
    'fulfillment.audit.read', 'denied', 'denied_role_or_grant')
  const missingMarker = await operator.get(paymentRoute, { headers: {
    'X-Moda-Case-Reference': caseReference, 'X-Moda-Reason-Code': reasonCode,
  }, params: queryParams(paymentFilters) })
  assert.equal(missingMarker.status(), 403, 'service audit search requires the anti-CSRF request marker')
  await assertNewSearchWasAudited(paymentsDb, 'payments_admin_audit_search_events', missingMarker,
    'payments.audit.read', 'denied', 'missing_request_marker')
  const invalidReason = await operator.get(fulfillmentRoute, { headers: {
    ...marker, 'X-Moda-Case-Reference': caseReference,
    'X-Moda-Reason-Code': `raw reason ${runId} buyer@example.test`,
  }, params: queryParams(fulfillmentFilters) })
  assert.equal(invalidReason.status(), 400, 'reason text is rejected in favor of the server allowlist')
  const invalidReasonAudit = await assertNewSearchWasAudited(fulfillmentDb,
    'fulfillment_admin_audit_search_events', invalidReason, 'fulfillment.audit.read', 'denied', 'invalid_reason_code')
  assert.equal(JSON.stringify(invalidReasonAudit).includes('buyer@example.test'), false,
    'denial audit stores only a fixed reason code')

  const forged = await operator.get(paymentRoute, { headers: {
    ...searchHeaders, 'X-Moda-Admin-Id': adminId, 'X-Moda-Admin-Actor-Type': 'admin',
    'X-Moda-Admin-Capability': 'payments.audit.read',
  }, params: queryParams(paymentFilters) })
  assert.equal(forged.status(), 403, 'client-supplied Admin actor and capability headers do not grant access')

  const selfGrant = await admin.put(`/api/v1/admin/accounts/${adminId}/grants`, {
    headers: marker,
    data: { changes: [{ capability: 'payments.audit.read', scopeType: 'global', scopeId: '*',
      granted: true, reason: 'Attempt a prohibited self grant' }] },
  })
  assert.equal(selfGrant.status(), 403, 'Identity still blocks a self-grant of the new audit capability')
  const invalidScope = await admin.put(`/api/v1/admin/accounts/${operatorId}/grants`, {
    headers: marker,
    data: { changes: [{ capability: 'fulfillment.audit.read', scopeType: 'seller', scopeId: 'deniz',
      granted: true, reason: 'The new search grant is global only' }] },
  })
  assert.equal(invalidScope.status(), 400, 'service audit capabilities reject finite resource scopes')
  const grantResponse = await admin.put(`/api/v1/admin/accounts/${operatorId}/grants`, {
    headers: marker,
    data: { changes: [
      { capability: 'payments.audit.read', scopeType: 'global', scopeId: '*', granted: true,
        reason: 'Review the Payments service audit feed' },
      { capability: 'fulfillment.audit.read', scopeType: 'global', scopeId: '*', granted: true,
        reason: 'Review the Fulfillment service audit feed' },
    ] },
  })
  assert.equal(grantResponse.status(), 204, 'Identity accepts only the two explicit global audit grants')
  const grantedSession = await (await operator.get('/api/v1/auth/session', { headers: marker })).json()
  for (const capability of ['payments.audit.read', 'fulfillment.audit.read'])
    assert.ok(grantedSession.adminGrants?.some(grant => grant.capability === capability &&
      grant.scopeType === 'global' && grant.scopeId === '*'), `${capability} is granted at global scope`)

  const emptyFilter = await operator.get(paymentRoute, { headers: searchHeaders,
    params: queryParams(paymentFilters, undefined, { action: '' }) })
  assert.equal(emptyFilter.status(), 400, 'empty optional filters are rejected instead of collapsing into null filters')
  await assertNewSearchWasAudited(paymentsDb, 'payments_admin_audit_search_events', emptyFilter,
    'payments.audit.read', 'denied', 'invalid_query')
  const whitespaceFilter = await operator.get(fulfillmentRoute, { headers: searchHeaders,
    params: queryParams(fulfillmentFilters, undefined, { targetType: '   ' }) })
  assert.equal(whitespaceFilter.status(), 400, 'whitespace-only optional filters are rejected')
  await assertNewSearchWasAudited(fulfillmentDb, 'fulfillment_admin_audit_search_events', whitespaceFilter,
    'fulfillment.audit.read', 'denied', 'invalid_query')

  await seedServiceEvents()
  const piiActor = `private-${runId}@example.test`
  const guidCustomerActor = randomUUID()
  await fulfillmentDb.query(`INSERT INTO fulfillment_audit_events
    (id,actor_type,actor_id,action,order_id,outcome,correlation_id,created_at)
    VALUES (gen_random_uuid(),'customer',$1,'return-requested',gen_random_uuid(),'succeeded',$2,clock_timestamp()),
           (gen_random_uuid(),'customer',$3,'return-requested',gen_random_uuid(),'succeeded',$4,clock_timestamp())`,
  [piiActor, `pii-email-${runId}`, guidCustomerActor, `pii-guid-${runId}`])

  const paymentFirst = await operator.get(paymentRoute, { headers: searchHeaders, params: queryParams() })
  if (paymentFirst.status() !== 200) {
    const correlationId = paymentFirst.headers()['x-correlation-id'] || ''
    const ownerAudit = correlationId
      ? await readSearchAudit(paymentsDb, 'payments_admin_audit_search_events', correlationId)
      : []
    const query = queryParams()
    assert.fail(`Payments audit search returned HTTP ${paymentFirst.status()}: ${await paymentFirst.text()}; context=${JSON.stringify({
      queryKeys: Object.keys(query),
      actorUserIdIsGuid: /^(?:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{32})$/i.test(query.actorUserId),
      from: query.from,
      until: query.until,
      correlationIdIsGuidN: /^[0-9a-f]{32}$/i.test(correlationId),
      caseReference: searchHeaders['X-Moda-Case-Reference'],
      reasonCode: searchHeaders['X-Moda-Reason-Code'],
      requestMarker: searchHeaders['X-Moda-Request'],
      persistedOwnerAudit: ownerAudit[0] ?? null,
    })}`)
  }
  assert.equal(paymentFirst.headers()['cache-control'], 'no-store')
  const paymentPage1 = await paymentFirst.json()
  assert.equal(paymentPage1.items.length, 25)
  assert.ok(paymentPage1.nextCursor, 'Payments uses bounded deterministic keyset pagination')
  assert.deepEqual(Object.keys(paymentPage1.items[0]).sort(), [
    'action', 'actorId', 'actorType', 'correlationId', 'createdAt', 'id', 'outcome', 'permission',
    'reason', 'scopeId', 'scopeType', 'targetId', 'targetType',
  ].sort(), 'the Payments response contains only documented safe event metadata')
  assert.equal(JSON.stringify(paymentPage1).toLowerCase().includes('amount'), false)
  assert.equal(JSON.stringify(paymentPage1).toLowerCase().includes('providerpayload'), false)
  assert.equal(JSON.stringify(paymentPage1).toLowerCase().includes('sellerSplits'.toLowerCase()), false)
  await assertNewSearchWasAudited(paymentsDb, 'payments_admin_audit_search_events', paymentFirst,
    'payments.audit.read', 'succeeded', 'admin_audit_search_review')

  const compactActorResponse = await operator.get(paymentRoute, { headers: searchHeaders,
    params: queryParams(paymentFilters, undefined, { actorUserId: operatorId.replaceAll('-', '') }) })
  assert.equal(compactActorResponse.status(), 200, 'GUID N-format actor filters are accepted')
  const compactActorPage = await compactActorResponse.json()
  assert.equal(compactActorPage.items.length, 25)
  const normalizedActorCursorResponse = await operator.get(paymentRoute, { headers: searchHeaders,
    params: queryParams(paymentFilters, compactActorPage.nextCursor) })
  assert.equal(normalizedActorCursorResponse.status(), 200,
    'the N-format cursor continues when the equivalent actor filter is supplied in D format')
  assert.equal((await normalizedActorCursorResponse.json()).items.length, 15)

  const paymentPage2Response = await operator.get(paymentRoute, { headers: searchHeaders,
    params: queryParams(paymentFilters, paymentPage1.nextCursor) })
  assert.equal(paymentPage2Response.status(), 200, 'the signed cursor is valid for the unchanged query')
  const paymentPage2 = await paymentPage2Response.json()
  assert.equal(paymentPage2.items.length, 15)
  const replayResponse = await operator.get(paymentRoute, { headers: searchHeaders,
    params: queryParams(paymentFilters, paymentPage1.nextCursor) })
  assert.equal(replayResponse.status(), 200, 'same-query cursor replay is permitted')
  const replay = await replayResponse.json()
  assert.deepEqual(replay.items.map(item => item.id), paymentPage2.items.map(item => item.id),
    'same-query cursor replay produces the same page')
  assert.equal(new Set([...paymentPage1.items, ...paymentPage2.items].map(item => item.id)).size, 40,
    'the pages are deterministic and contain no duplicate events')
  assert.ok(paymentPage1.items.slice(1).every((item, index) =>
    new Date(paymentPage1.items[index].createdAt) >= new Date(item.createdAt)),
  'Payments returns newest events first')
  const correlationFilter = await operator.get(paymentRoute, { headers: searchHeaders,
    params: queryParams(paymentFilters, undefined, { correlationId: `${runId}-1` }) })
  assert.equal(correlationFilter.status(), 200)
  const correlatedItems = (await correlationFilter.json()).items
  assert.equal(correlatedItems.length, 1, 'correlation filters are exact and bounded')
  assert.equal(correlatedItems[0].correlationId, `${runId}-1`)

  const changedFilter = await operator.get(paymentRoute, { headers: searchHeaders,
    params: queryParams(paymentFilters, paymentPage1.nextCursor, { action: 'changed-query' }) })
  assert.equal(changedFilter.status(), 400, 'a cursor cannot be reused after a filter changes')
  const changedCase = await operator.get(paymentRoute, {
    headers: { ...searchHeaders, 'X-Moda-Case-Reference': `${caseReference}-other` },
    params: queryParams(paymentFilters, paymentPage1.nextCursor),
  })
  assert.equal(changedCase.status(), 400, 'a cursor is bound to its support case')
  const tampered = await operator.get(paymentRoute, { headers: searchHeaders,
    params: queryParams(paymentFilters, (paymentPage1.nextCursor.startsWith('A') ? 'B' : 'A') +
      paymentPage1.nextCursor.slice(1)) })
  assert.equal(tampered.status(), 400, 'a modified cursor signature is rejected')
  const anotherActor = await admin.get(paymentRoute, { headers: searchHeaders,
    params: { ...queryParams(paymentFilters, paymentPage1.nextCursor), actorUserId: operatorId } })
  assert.equal(anotherActor.status(), 400, 'a cursor is bound to the authenticated actor')
  const otherServiceCursor = await operator.get(fulfillmentRoute, { headers: searchHeaders,
    params: queryParams(paymentFilters, paymentPage1.nextCursor) })
  assert.equal(otherServiceCursor.status(), 400, 'a cursor cannot cross service boundaries')
  const invalidRange = await operator.get(paymentRoute, { headers: searchHeaders,
    params: queryParams(paymentFilters, undefined,
      { from: new Date(Date.now() - 91 * 86_400_000).toISOString() }) })
  assert.equal(invalidRange.status(), 400, 'date ranges wider than 90 days are rejected')

  const fulfillmentResponse = await operator.get(fulfillmentRoute, { headers: searchHeaders,
    params: queryParams(fulfillmentFilters) })
  assert.equal(fulfillmentResponse.status(), 200)
  assert.equal(fulfillmentResponse.headers()['cache-control'], 'no-store')
  const fulfillmentPage = await fulfillmentResponse.json()
  assert.equal(fulfillmentPage.items.length, 25)
  await assertNewSearchWasAudited(fulfillmentDb, 'fulfillment_admin_audit_search_events', fulfillmentResponse,
    'fulfillment.audit.read', 'succeeded', 'admin_audit_search_review')
  assert.equal(JSON.stringify(fulfillmentPage).includes(piiActor), false,
    'Fulfillment never returns a customer actor identifier that may contain personal information')
  const customerActorSearch = await operator.get(fulfillmentRoute, { headers: searchHeaders,
    params: queryParams({ action: 'return-requested', targetType: 'order' }, undefined,
      { actorUserId: guidCustomerActor }) })
  assert.equal(customerActorSearch.status(), 200)
  const redacted = (await customerActorSearch.json()).items.find(item => item.action === 'return-requested')
  assert.ok(redacted, 'Guid actor filters still locate the customer-owned operational event')
  assert.equal(redacted.actorId, null, 'customer actor IDs are redacted from returned metadata')
  assert.equal(redacted.actorType, 'customer')
  const emailActorFilter = await operator.get(fulfillmentRoute, { headers: searchHeaders,
    params: queryParams({ action: 'return-requested', targetType: 'order' }, undefined,
      { actorUserId: piiActor }) })
  assert.equal(emailActorFilter.status(), 400, 'email-shaped actor filters are rejected to prevent PII-based event lookup')
  await assertNewSearchWasAudited(fulfillmentDb, 'fulfillment_admin_audit_search_events', emailActorFilter,
    'fulfillment.audit.read', 'denied', 'invalid_query')
  assert.equal((await emailActorFilter.text()).includes(piiActor), false,
    'validation errors do not echo the rejected email filter')

  const anonymousResponse = await anonymous.get(paymentRoute, { headers: searchHeaders, params: queryParams() })
  assert.equal(anonymousResponse.status(), 401, 'anonymous callers cannot search service audits')
  const customerResponse = await customer.get(fulfillmentRoute, { headers: searchHeaders,
    params: queryParams(fulfillmentFilters) })
  assert.equal(customerResponse.status(), 403, 'customer roles cannot search Fulfillment audits')
  await assertNewSearchWasAudited(fulfillmentDb, 'fulfillment_admin_audit_search_events', customerResponse,
    'fulfillment.audit.read', 'denied', 'denied_role_or_grant')

  const uiContext = await browser.newPage({ baseURL, viewport: { width: 390, height: 844 } })
  ui = uiContext
  await signInPage(ui, 'operator', process.env.MODA_OPERATOR_PASSWORD || 'operator-local')
  await ui.goto('/admin', { waitUntil: 'domcontentloaded' })
  const workspace = ui.locator('.admin-access')
  await workspace.waitFor()
  await ui.getByRole('button', { name: 'English', exact: true }).click()
  const serviceSelect = workspace.getByLabel('Owning service', { exact: true })
  await serviceSelect.selectOption('payments')
  await workspace.getByLabel('Support case reference', { exact: true }).fill(caseReference)
  const today = new Date().toISOString().slice(0, 10)
  await workspace.getByLabel('From date', { exact: true }).fill(today)
  await workspace.getByLabel('Until date', { exact: true }).fill(today)
  await workspace.getByLabel('Actor user ID', { exact: true }).fill(operatorId)
  await workspace.getByLabel('Action', { exact: true }).fill('audit-search')
  await workspace.getByRole('button', { name: 'Search audit events', exact: true }).click()
  await workspace.getByRole('heading', { name: 'Payments audit events', exact: true }).waitFor()
  await workspace.locator('.admin-audit-table').waitFor()
  await serviceSelect.selectOption('fulfillment')
  await workspace.getByRole('heading', { name: 'Fulfillment audit events', exact: true }).waitFor()
  await workspace.getByLabel('Action', { exact: true }).fill('return-request-list-read')
  await workspace.getByLabel('Target type', { exact: true }).fill('return-request-list')
  await workspace.getByRole('button', { name: 'Search audit events', exact: true }).click()
  await workspace.locator('.admin-audit-table').waitFor()
  await ui.getByRole('button', { name: 'Türkçe', exact: true }).click()
  await workspace.getByLabel('Destek vaka referansı', { exact: true }).waitFor()
  await workspace.getByRole('heading', { name: 'Teslimat denetim kayıtları', exact: true }).waitFor()
  await workspace.getByLabel('Destek vaka referansı', { exact: true }).focus()
  await ui.keyboard.press('Tab')
  assert.equal(await ui.evaluate(() => document.activeElement?.tagName), 'INPUT',
    'keyboard navigation moves from the case reference to the actor filter')
  for (const viewport of [{ width: 320, height: 844 }, { width: 768, height: 1024 }, { width: 1440, height: 900 }]) {
    await ui.setViewportSize(viewport)
    const layout = await workspace.evaluate(element => ({
      failed: element.scrollWidth > element.clientWidth + 1 ||
        element.getBoundingClientRect().left < -1 ||
        element.getBoundingClientRect().right > document.documentElement.clientWidth + 1,
      pageOverflow: document.documentElement.scrollWidth > document.documentElement.clientWidth + 1,
    }))
    assert.equal(layout.failed || layout.pageOverflow, false,
      `Admin service audit workspace fits ${viewport.width}px without page overflow`)
  }
  await ui.route('**/api/v1/admin/fulfillment/audit-events*', route => route.fulfill({
    status: 503, contentType: 'application/problem+json', body: JSON.stringify({ code: 'dependency_unavailable' }),
  }))
  await workspace.getByRole('button', { name: 'Denetim kayıtlarını ara', exact: true }).click()
  await workspace.getByRole('alert').filter({ hasText: 'Denetim kayıtları yüklenemedi.' }).waitFor()
  await ui.unrouteAll()

  for (const table of ['payments_admin_audit_search_events', 'fulfillment_admin_audit_search_events']) {
    const db = table.startsWith('payments') ? paymentsDb : fulfillmentDb
    await assert.rejects(db.query(`UPDATE ${table} SET result_count=result_count WHERE actor_id=$1`, [operatorId]),
      error => error.code === '23514', `${table} preserves append-only search records`)
  }
  console.log('Verified global grants and denial audits, safe metadata, independent service ownership, bounded filters, signed/replayable cursors, PII redaction, bilingual Admin feeds, responsive layouts, and immutable search audits.')
} catch (error) {
  const detail = String(error instanceof Error ? error.stack ?? error.message : error)
    .split('\n').slice(0, 5).join(' | ').slice(0, 1200)
  const annotation = detail.replace(/%/g, '%25').replace(/\r/g, '%0D')
    .replace(/\n/g, '%0A').replace(/:/g, '%3A').replace(/,/g, '%2C')
  console.log(`::error title=Admin service audit search failed::${annotation}`)
  throw error
} finally {
  await Promise.all([paymentsDb.end(), fulfillmentDb.end()])
  await Promise.all([admin.dispose(), operator.dispose(), customer.dispose(), anonymous.dispose()])
  await ui?.close()
  await browser.close()
}
