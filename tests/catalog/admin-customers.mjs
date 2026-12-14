import assert from 'node:assert/strict'
import { chromium, request as playwrightRequest } from 'playwright'
import { signInApi, signInPage } from './mfa.mjs'

const baseURL = 'http://storefront'
const headers = { 'X-Moda-Request': '1' }
const slug = process.env.MODA_TEST_SLUG
assert.ok(slug && /^[a-z0-9-]+$/.test(slug), 'Set MODA_TEST_SLUG to a unique run identifier')
const runId = slug + '-admin-customer-' + Date.now().toString(36)
const password = 'Local-fixture-password-1!'
const admin = await playwrightRequest.newContext({ baseURL })
const operator = await playwrightRequest.newContext({ baseURL })
const customer = await playwrightRequest.newContext({ baseURL })

async function createCustomer(suffix) {
  const email = `${runId}-${suffix}@example.test`
  const registered = await customer.post('/api/v1/auth/customers/register', {
    headers, data: { email, password, displayName: `Fixture ${suffix}` },
  })
  assert.equal(registered.status(), 201, 'register a synthetic customer')
  const { id } = await registered.json()
  let message
  for (let attempt = 0; attempt < 20; attempt++) {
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
  assert.ok(message, 'verification email is delivered to the synthetic customer')
  const link = message.Text.match(/https?:\/\/[^\s<>]+/)?.[0]
  assert.ok(link, 'verification email contains the link')
  const linkUrl = new URL(link)
  const verified = await customer.post('/api/v1/auth/email/verify', {
    headers, data: { userId: linkUrl.searchParams.get('userId'), token: linkUrl.searchParams.get('token') },
  })
  assert.equal(verified.status(), 204, 'verify the synthetic customer email')
  return { id, email }
}

try {
  const first = await createCustomer('one')
  const second = await createCustomer('two')
  await signInApi(customer, first.email, password)
  await signInApi(admin, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local')
  await signInApi(operator, 'operator', process.env.MODA_OPERATOR_PASSWORD || 'operator-local')
  const adminSession = await (await admin.get('/api/v1/auth/session')).json()
  const operatorSession = await (await operator.get('/api/v1/auth/session')).json()
  assert.equal(adminSession.role, 'Admin')
  assert.equal(operatorSession.role, 'Admin')

  const targetPath = `/api/v1/admin/customers/${first.id}`
  const supportContext = {
    ...headers,
    'X-Moda-Case-Reference': `CASE-${runId}`,
    'X-Moda-Case-Reason': 'Customer requested an account access review',
  }
  const invalidCaseReference = await operator.get('/api/v1/admin/customers', {
    params: { q: runId, limit: 10 },
    headers: { ...supportContext, 'X-Moda-Case-Reference': 'ORDER-4111-1111-1111-1111' },
  })
  assert.equal(invalidCaseReference.status(), 400,
    'Identity rejects case references containing payment-number-like digit sequences')
  assert.equal((await operator.get(targetPath, { headers: supportContext })).status(), 403,
    'an Admin without customer read grant cannot view account data')
  assert.equal((await operator.post(`${targetPath}/status-transitions`, {
    headers, data: { status: 'suspended', caseReference: `CASE-${runId}`, reason: 'Customer requested a temporary pause' },
  })).status(), 403, 'an Admin without account-scoped status grant cannot suspend a customer')

  const grant = await admin.put(`/api/v1/admin/accounts/${operatorSession.id}/grants`, { headers, data: { changes: [
    { capability: 'identity.customers.read', scopeType: 'global', scopeId: '*', granted: true, reason: 'Run scoped customer support checks' },
    { capability: 'identity.customers.status', scopeType: 'account', scopeId: first.id, granted: true, reason: 'Run scoped customer status checks' },
  ] } })
  assert.equal(grant.status(), 204, 'grant customer read and one-account status capabilities')

  const search = await operator.get('/api/v1/admin/customers', {
    params: { q: runId, limit: 10 }, headers: supportContext,
  })
  assert.equal(search.status(), 200, 'global customer search succeeds')
  const results = (await search.json()).items
  assert.equal(results.length, 2)
  const masked = results.find(item => item.id === first.id)
  assert.ok(masked)
  assert.notEqual(masked.email, first.email, 'search results mask email')
  assert.match(masked.email, /\*\*\*@example\.test$/)
  assert.equal(Object.hasOwn(masked, 'phone'), true)
  assert.equal(Object.hasOwn(masked, 'fullPhone'), false)

  const detail = await operator.get(targetPath, { headers: supportContext })
  assert.equal(detail.status(), 200, 'case-referenced detail is available with the read grant')
  assert.equal((await detail.json()).email, first.email, 'detail exposes contact data only after grant and reason')
  assert.equal((await operator.get(`/api/v1/admin/customers/${second.id}`, { headers: supportContext })).status(), 200,
    'global read access includes the other customer')

  const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })
  for (const viewport of [
    { width: 320, height: 844, isMobile: true, hasTouch: true },
    { width: 768, height: 1024 },
    { width: 1440, height: 900 },
  ]) {
    const page = await browser.newPage({ baseURL, viewport: { width: viewport.width, height: viewport.height },
      isMobile: viewport.isMobile, hasTouch: viewport.hasTouch })
    try {
      await signInPage(page, 'operator', process.env.MODA_OPERATOR_PASSWORD || 'operator-local')
      await page.goto('/admin', { waitUntil: 'domcontentloaded' })
      const workspace = page.locator('.admin-customer-workspace')
      await workspace.getByRole('heading', { name: 'Customer support', exact: true }).waitFor()
      await workspace.getByLabel('Name, email, phone, or account ID').fill(runId)
      const caseReferenceInput = workspace.getByLabel('Support case reference')
      await caseReferenceInput.fill('ORDER.4111.1111.1111.1111')
      assert.equal(await caseReferenceInput.evaluate(input => input.validity.valid), false,
        'the customer support form blocks payment-number-like case references')
      await caseReferenceInput.fill(`CASE-${runId}`)
      await workspace.getByLabel('Access reason').fill('Customer account support check')
      await workspace.locator('.admin-customer-search').getByRole('button', { name: 'Search', exact: true }).click()
      const row = workspace.locator('.admin-customer-result').filter({ hasText: 'Fixture one' })
      await row.waitFor()
      await row.getByRole('button', { name: 'Open for this case', exact: true }).click()
      const emailDetail = workspace.locator('.admin-customer-details dl > div')
        .filter({ hasText: 'Email' }).locator('dd')
      await emailDetail.getByText(first.email, { exact: false }).waitFor()
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
        `Admin customer support fits ${viewport.width}px without horizontal scrolling`)
    } finally { await page.close() }
  }
  await browser.close()

  const deniedStatus = await operator.post(`/api/v1/admin/customers/${second.id}/status-transitions`, {
    headers, data: { status: 'suspended', caseReference: `CASE-${runId}`, reason: 'Unscoped status attempt' },
  })
  assert.equal(deniedStatus.status(), 403, 'an account-scoped status grant cannot cross customer boundaries')
  const missingReason = await operator.get(targetPath, {
    headers: { ...headers, 'X-Moda-Case-Reference': `CASE-${runId}` },
  })
  assert.equal(missingReason.status(), 400, 'sensitive detail requires a case reason')

  const suspended = await operator.post(`${targetPath}/status-transitions`, { headers, data: {
    status: 'suspended', caseReference: `CASE-${runId}`, reason: 'Customer requested temporary suspension',
  } })
  assert.equal(suspended.status(), 204, 'authorized suspension is applied')
  const suspendCorrelation = suspended.headers()['x-correlation-id']
  assert.ok(suspendCorrelation)
  assert.equal((await (await customer.get('/api/v1/auth/session')).json()).role, null,
    'suspension revokes the customer session')
  assert.equal((await operator.post(`${targetPath}/status-transitions`, { headers, data: {
    status: 'suspended', caseReference: `CASE-${runId}`, reason: 'Retry suspension',
  } })).status(), 409, 'repeated suspension is a conflict')

  const audit = await admin.get('/api/v1/admin/audit-events', { params: {
    actorUserId: operatorSession.id, action: 'customer-status-transition', targetId: first.id,
    correlationId: suspendCorrelation,
  } })
  assert.equal(audit.status(), 200, 'privileged customer audit is searchable')
  const events = (await audit.json()).items
  assert.equal(events.length, 1)
  assert.equal(events[0].permission, 'identity.customers.status')
  assert.equal(events[0].outcome, 'succeeded')
  assert.equal(events[0].reason, `case:CASE-${runId}; Customer requested temporary suspension`)
  assert.equal(events[0].targetId, first.id)

  const reactivated = await operator.post(`${targetPath}/status-transitions`, { headers, data: {
    status: 'active', caseReference: `CASE-${runId}`, reason: 'Customer access review completed',
  } })
  assert.equal(reactivated.status(), 204, 'authorized reactivation is applied')
  const freshSession = await playwrightRequest.newContext({ baseURL })
  await signInApi(freshSession, first.email, password)
  assert.equal((await (await freshSession.get('/api/v1/auth/session')).json()).role, 'Customer',
    'reactivated customer can establish a new session')
  await freshSession.dispose()
} finally {
  await admin.dispose()
  await operator.dispose()
  await customer.dispose()
}
