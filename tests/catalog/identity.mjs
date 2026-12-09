import assert from 'node:assert/strict'
import { invalidTotp, signInPage, totp } from './mfa.mjs'
import { chromium, request as playwrightRequest } from 'playwright'

const baseURL = 'http://storefront'
const slug = process.env.MODA_TEST_SLUG
assert.ok(slug && /^[a-z0-9-]+$/.test(slug), 'Set MODA_TEST_SLUG to a unique run identifier')
const accountRun = slug + '-' + Date.now().toString(36)
const identityProductSlug = slug + '-identity-' + Date.now().toString(36)
const headers = { 'X-Moda-Request': '1' }
const password = 'Local-fixture-password-1!'
const newPassword = 'Local-fixture-password-2!'
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })
const publicApi = await playwrightRequest.newContext({ baseURL })
let customerSessionCheck

async function post(request, path, data, expected) {
  const response = await request.post('/api/v1/' + path, { headers, data })
  assert.equal(response.status(), expected, path)
  return response
}

async function signIn(page, account, secret) {
  return signInPage(page, account, secret)
}

async function newAccountPage() {
  const page = await browser.newPage({ baseURL, viewport: { width: 390, height: 844 } })
  await page.goto('/sign-in')
  await page.getByRole('button', { name: 'English' }).click()
  return page
}

async function checkEmail(page, email, path) {
  for (let attempt = 0; attempt < 15; attempt++) {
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

async function verifyEmail(page, email) {
  await checkEmail(page, email, '/verify-email')
  await page.getByRole('button', { name: 'Verify email', exact: true }).click()
  await page.getByText('Email verified. You can now sign in.').waitFor()
}

try {
  const customer = await newAccountPage()
  const customerEmail = 'customer-' + accountRun + '@example.test'
  await customer.goto('/register')
  await customer.getByLabel('Display name').fill('Customer Fixture')
  await customer.getByLabel('Email', { exact: true }).fill(customerEmail)
  await customer.getByLabel('New password').fill(password)
  await customer.getByRole('button', { name: 'Create account' }).click()
  await customer.getByText('Check your email to verify your account.').waitFor()
  await post(customer.request, 'auth/login', { email: customerEmail, password }, 401)
  await verifyEmail(customer, customerEmail)
  await signIn(customer, customerEmail, password)
  assert.equal((await (await customer.request.get('/api/v1/auth/session')).json()).role, 'Customer')
  assert.equal((await customer.request.get('/api/v1/admin/seller-applications')).status(), 403)
  const customerSessionCookie = (await customer.context().cookies(baseURL)).find(cookie => cookie.name === 'moda.session')
  assert.ok(customerSessionCookie, 'customer sign-in creates a session cookie')
  customerSessionCheck = await playwrightRequest.newContext({
    baseURL, extraHTTPHeaders: { Cookie: `${customerSessionCookie.name}=${customerSessionCookie.value}` },
  })
  await customer.close()

  const recovery = await newAccountPage()
  await recovery.goto('/recover')
  await recovery.getByLabel('Email', { exact: true }).fill(customerEmail)
  await recovery.getByRole('button', { name: 'Send reset link' }).click()
  await recovery.getByText('If an eligible account exists, a reset link will be sent.').waitFor()
  await checkEmail(recovery, customerEmail, '/reset-password')
  await recovery.getByLabel('New password').fill(newPassword)
  await recovery.getByRole('button', { name: 'Reset password', exact: true }).click()
  await recovery.getByText('Password reset. Sign in again with your new password.').waitFor()
  assert.equal((await (await customerSessionCheck.get('/api/v1/auth/session')).json()).role, null)
  await customerSessionCheck.dispose()
  customerSessionCheck = undefined
  await post(recovery.request, 'auth/login', { email: customerEmail, password }, 401)
  await signIn(recovery, customerEmail, newPassword)
  await recovery.getByRole('button', { name: 'Sign out', exact: true }).click()
  await recovery.getByRole('link', { name: 'Sign in', exact: true }).waitFor()
  await recovery.close()
  await customer.close()

  const applicant = await newAccountPage()
  const sellerSlug = 'boutique-' + accountRun
  const sellerEmail = sellerSlug + '@example.test'
  const boutiqueName = 'Boutique Fixture ' + accountRun
  await applicant.goto('/register/boutique')
  await applicant.getByLabel('Display name').fill('Boutique Owner')
  await applicant.getByLabel('Email', { exact: true }).fill(sellerEmail)
  await applicant.getByLabel('Boutique name').fill(boutiqueName)
  await applicant.getByLabel('Boutique URL slug').fill(sellerSlug)
  await applicant.getByLabel('New password').fill(password)
  await applicant.getByRole('button', { name: 'Submit application' }).click()
  await applicant.getByText('Verify your email. A MODA admin will review your boutique application.').waitFor()
  await verifyEmail(applicant, sellerEmail)
  await signIn(applicant, sellerEmail, password)
  await applicant.getByText('Your boutique application is pending review.').waitFor()
  const publicProduct = await (await publicApi.get('/api/catalog/products/canvas-tote')).json()
  const applicantVariantId = publicProduct.variants[0].id
  await post(applicant.request, 'seller/offers', { variantId: applicantVariantId, terms: { priceMinor: 92000, stock: 1 } }, 403)
  await applicant.close()

  const admin = await newAccountPage()
  const adminMfa = await signIn(admin, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local')
  assert.ok(adminMfa?.enrollmentCode, 'Admin sign-in completes a TOTP challenge')
  const adminSecret = adminMfa?.secret || process.env.MODA_TEST_MFA_SECRET
  assert.ok(adminSecret, 'development Admin fixture must have a test MFA seed')
  await post(admin.request, 'auth/login', {
    email: 'admin@moda.local', password: process.env.MODA_ADMIN_PASSWORD || 'admin-local',
  }, 202)
  await post(admin.request, 'auth/mfa/challenge', { code: invalidTotp(adminSecret) }, 401)
  await post(admin.request, 'auth/mfa/challenge', { code: adminMfa.enrollmentCode }, 401)
  const adminSession = await (await admin.request.get('/api/v1/auth/session')).json()
  assert.equal(adminSession.role, 'Admin')
  await admin.getByRole('heading', { name: 'Admin grants', exact: true }).waitFor()
  await admin.getByRole('heading', { name: 'Audit history', exact: true }).waitFor()
  const auditActorFilter = 'no-events-' + accountRun
  const delayAuditResponse = async route => {
    await new Promise(resolve => setTimeout(resolve, 500))
    await route.continue()
  }
  await admin.route('**/api/v1/admin/audit-events*', delayAuditResponse)
  await admin.route('**/api/v1/admin/catalog/audit-events*', delayAuditResponse)
  await admin.getByLabel('Actor user ID', { exact: true }).fill(auditActorFilter)
  await admin.getByRole('button', { name: 'Search audit events', exact: true }).click()
  await admin.getByText('Loading audit events…', { exact: true }).first().waitFor()
  const emptyAuditMessages = admin.getByText('No audit events matched these filters.', { exact: true })
  await emptyAuditMessages.nth(1).waitFor()
  assert.equal(await emptyAuditMessages.count(), 2,
    'the all-services audit workspace shows an empty state for both services')
  await admin.unroute('**/api/v1/admin/audit-events*')
  await admin.unroute('**/api/v1/admin/catalog/audit-events*')
  const auditServiceSelect = admin.locator('section[aria-labelledby="admin-audit-heading"] select').first()
  await admin.route('**/api/v1/admin/catalog/audit-events*', route => route.fulfill({
    status: 503, contentType: 'application/json', body: JSON.stringify({ error: 'test outage' }),
  }))
  await auditServiceSelect.selectOption('catalog')
  await admin.getByRole('alert').filter({ hasText: 'Could not load audit events.' }).waitFor()
  await admin.unroute('**/api/v1/admin/catalog/audit-events*')
  await auditServiceSelect.selectOption('all')
  for (const viewport of [{ width: 390, height: 844 }, { width: 768, height: 1024 }, { width: 1280, height: 900 }]) {
    await admin.setViewportSize(viewport)
    assert.ok(await admin.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
      'Admin grant and audit workspace fits ' + viewport.width + 'px')
  }
  const selfGrant = await admin.request.put('/api/v1/admin/accounts/' + adminSession.id + '/grants', { headers, data: {
    changes: [{ capability: 'identity.mfa.recover', scopeType: 'account', scopeId: adminSession.id,
      granted: true, reason: 'Self-grant denial check' }],
  } })
  assert.equal(selfGrant.status(), 403, 'a grant manager cannot grant itself additional access')
  assert.equal((await admin.request.post('/api/v1/admin/products', { headers, data: {
    slug: slug + '-missing-reason', name: 'Reason required ' + slug, category: 'Accessories', sizes: ['One size'],
  } })).status(), 400, 'Catalog product writes require an audit reason')
  assert.equal((await admin.request.post('/api/v1/admin/products', { headers, data: {
    slug: identityProductSlug, name: 'Identity fixture ' + identityProductSlug, category: 'Accessories', sizes: ['M'],
    reason: 'Create an independent Identity journey product',
  } })).status(), 201)
  const product = await (await publicApi.get('/api/catalog/products/' + identityProductSlug)).json()
  const variantId = product.variants.find(variant => variant.label === 'M').id
  const terms = { priceMinor: 92000, stock: 1 }
  const operator = await newAccountPage()
  await signIn(operator, 'operator', process.env.MODA_OPERATOR_PASSWORD || 'operator-local')
  let operatorSession = await (await operator.request.get('/api/v1/auth/session')).json()
  assert.equal(operatorSession.role, 'Admin')
  const priorGrantsResponse = await admin.request.get('/api/v1/admin/accounts/' + operatorSession.id + '/grants')
  assert.equal(priorGrantsResponse.status(), 200)
  const priorGrants = (await priorGrantsResponse.json()).items
  if (priorGrants.length > 0) {
    const resetGrants = await admin.request.put('/api/v1/admin/accounts/' + operatorSession.id + '/grants', { headers, data: {
      changes: priorGrants.map(grant => ({ capability: grant.capability, scopeType: grant.scopeType,
        scopeId: grant.scopeId, granted: false, reason: 'Reset the limited Admin integration fixture' })),
    } })
    assert.equal(resetGrants.status(), 204)
    operatorSession = await (await operator.request.get('/api/v1/auth/session')).json()
  }
  assert.deepEqual(operatorSession.adminGrants, [], 'the limited Admin fixture starts without grants')
  const grantRoute = '**/api/v1/admin/accounts/' + operatorSession.id + '/grants'
  await admin.getByLabel('Target Admin user ID', { exact: true }).fill(operatorSession.id)
  await admin.route(grantRoute, async route => {
    await new Promise(resolve => setTimeout(resolve, 500))
    await route.continue()
  })
  const emptyGrantMessage = admin.getByText('No active grants loaded.', { exact: true })
  await admin.getByRole('button', { name: 'Load grants', exact: true }).click()
  await admin.getByText('Loading grants…', { exact: true }).waitFor()
  await emptyGrantMessage.waitFor({ state: 'hidden' })
  await emptyGrantMessage.waitFor({ state: 'visible' })
  await admin.unroute(grantRoute)
  await admin.route(grantRoute, route => route.fulfill({
    status: 503, contentType: 'application/json', body: JSON.stringify({ error: 'test outage' }),
  }))
  await admin.getByRole('button', { name: 'Load grants', exact: true }).click()
  await admin.getByRole('alert').filter({ hasText: 'The service is unavailable. Please try again.' }).waitFor()
  await admin.unroute(grantRoute)
  assert.equal((await operator.request.get('/api/v1/admin/seller-applications')).status(), 403)
  assert.equal((await operator.request.get('/api/v1/admin/products')).status(), 403)
  assert.equal((await operator.request.post('/api/v1/admin/products', { headers, data: {} })).status(), 403)
  assert.equal((await operator.request.put('/api/v1/admin/accounts/' + operatorSession.id + '/grants', {
    headers, data: { changes: [{ capability: 'identity.grants.manage', scopeType: 'global', scopeId: '*', granted: true, reason: 'self grant attempt' }] },
  })).status(), 403, 'an Admin without grant authority cannot grant itself')

  const sellerApplicationsResponse = await admin.request.get('/api/v1/admin/seller-applications')
  assert.equal(sellerApplicationsResponse.status(), 200)
  const applications = (await sellerApplicationsResponse.json()).items
  const targetApplication = applications.find(item => item.boutiqueName === boutiqueName)
  assert.ok(targetApplication, 'the new boutique application is visible to the bootstrapped Admin')
  const makeScopedProduct = async suffix => {
    const response = await admin.request.post('/api/v1/admin/products', { headers, data: {
      slug: identityProductSlug + '-scope-' + suffix,
      name: 'Scoped product ' + suffix + ' ' + slug,
      category: 'Accessories',
      sizes: ['One size'],
    reason: 'Create a scoped authorization fixture',
    } })
    assert.equal(response.status(), 201)
    return (await response.json()).id
  }
  const scopedProductId = await makeScopedProduct('a')
  const otherProductId = await makeScopedProduct('b')
  const changes = [
    ['identity.sellers.read', 'seller', targetApplication.sellerId],
    ['identity.sellers.decide', 'seller', targetApplication.sellerId],
    ['identity.audit.read', 'global', '*'],
    ['catalog.products.read', 'product', scopedProductId],
    ['catalog.products.edit', 'product', scopedProductId],
    ['catalog.audit.read', 'product', scopedProductId],
  ].map(([capability, scopeType, scopeId]) => ({
    capability, scopeType, scopeId, granted: true, reason: 'Scoped Admin grant integration check',
  }))
  const grantResponse = await admin.request.put('/api/v1/admin/accounts/' + operatorSession.id + '/grants', { headers, data: { changes } })
  assert.equal(grantResponse.status(), 204)
  const grantCorrelationId = grantResponse.headers()['x-correlation-id']
  assert.ok(grantCorrelationId, 'grant changes return a trusted correlation ID')

  const scopedApplications = await operator.request.get('/api/v1/admin/seller-applications')
  assert.equal(scopedApplications.status(), 200)
  const scopedApplicationItems = (await scopedApplications.json()).items
  assert.ok(scopedApplicationItems.some(item => item.id === targetApplication.id))
  assert.ok(scopedApplicationItems.every(item => item.sellerId === targetApplication.sellerId), 'seller read scope filters the application list')
  assert.equal((await operator.request.get('/api/v1/admin/sellers/adim')).status(), 403, 'seller grants do not cross seller boundaries')

  const scopedProducts = await operator.request.get('/api/v1/admin/products')
  assert.equal(scopedProducts.status(), 200)
  assert.deepEqual((await scopedProducts.json()).items.map(item => item.id), [scopedProductId], 'Catalog reads only the granted product scope')
  const translations = { tr: { name: 'Kapsamlı ürün ' + slug, category: 'Aksesuar' }, en: { name: 'Scoped product ' + slug, category: 'Accessories' } }
  const catalogReason = 'Update scoped product translations for authorization verification'
  const allowedEdit = await operator.request.put('/api/v1/admin/products/' + scopedProductId, { headers, data: { translations, reason: catalogReason } })
  assert.equal(allowedEdit.status(), 204)
  const editCorrelationId = allowedEdit.headers()['x-correlation-id']
  assert.ok(editCorrelationId, 'Catalog changes return a trusted correlation ID')
  assert.equal((await operator.request.put('/api/v1/admin/products/' + otherProductId, { headers, data: { translations } })).status(), 403,
    'Catalog edit grants cannot be reused for another product')

  const catalogAuditResponse = await operator.request.get('/api/v1/admin/catalog/audit-events', { params: {
    actorUserId: operatorSession.id, targetId: scopedProductId, correlationId: editCorrelationId,
  } })
  assert.equal(catalogAuditResponse.status(), 200)
  const catalogAudit = (await catalogAuditResponse.json()).items
  assert.equal(catalogAudit.length, 1)
  assert.equal(catalogAudit[0].permission, 'catalog.products.edit')
  assert.equal(catalogAudit[0].targetId, scopedProductId)
  assert.equal(catalogAudit[0].scopeId, scopedProductId)
  assert.equal(catalogAudit[0].correlationId, editCorrelationId)
  assert.equal(catalogAudit[0].outcome, 'succeeded')
  assert.equal(catalogAudit[0].reason, catalogReason)

  const grantAuditResponse = await admin.request.get('/api/v1/admin/audit-events', { params: {
    actorUserId: adminSession.id, action: 'grant-added', correlationId: grantCorrelationId,
  } })
  assert.equal(grantAuditResponse.status(), 200)
  const grantAudit = (await grantAuditResponse.json()).items
  assert.equal(grantAudit.length, changes.length)
  assert.ok(grantAudit.every(item => item.reason === 'Scoped Admin grant integration check' && item.outcome === 'succeeded'))
  const pagedAuditResponse = await admin.request.get('/api/v1/admin/audit-events', { params: {
    actorUserId: adminSession.id, limit: 1,
  } })
  assert.equal(pagedAuditResponse.status(), 200)
  const pageCursor = (await pagedAuditResponse.json()).nextCursor
  assert.ok(pageCursor, 'Identity audit search returns a cursor for a second page')
  assert.equal((await admin.request.get('/api/v1/admin/audit-events', { params: {
    actorUserId: adminSession.id, action: 'grant-added', limit: 1, cursor: pageCursor,
  } })).status(), 400, 'an audit cursor cannot be reused with different filters')

  const revokeRead = await admin.request.put('/api/v1/admin/accounts/' + operatorSession.id + '/grants', { headers, data: {
    changes: [{ capability: 'identity.sellers.read', scopeType: 'seller', scopeId: targetApplication.sellerId,
      granted: false, reason: 'Verify immediate revocation' }],
  } })
  assert.equal(revokeRead.status(), 204)
  assert.equal((await operator.request.get('/api/v1/admin/seller-applications')).status(), 403,
    'grant revocation applies to an existing Admin session on the next request')
  await operator.close()

  const application = admin.getByRole('listitem').filter({ has: admin.getByRole('heading', { name: boutiqueName }) })
  await application.getByLabel('Decision reason').fill('Approve the verified boutique fixture')
  await application.getByRole('button', { name: 'Approve', exact: true }).click()
  await application.getByText(/^Approved ·/).waitFor()
  const seller = await newAccountPage()
  const sellerMfa = await signIn(seller, sellerEmail, password)
  assert.equal(sellerMfa.recoveryCodes.length, 10, 'new Seller enrollment issues ten recovery codes')
  await seller.getByRole('button', { name: 'Change authenticator', exact: true }).waitFor()
  const session = await (await seller.request.get('/api/v1/auth/session')).json()
  assert.equal(session.role, 'Seller')
  assert.equal(session.name, boutiqueName)

  await post(seller.request, 'auth/logout', {}, 204)
  await post(seller.request, 'auth/login', { email: sellerEmail, password }, 202)
  await post(seller.request, 'auth/mfa/challenge', { recoveryCode: sellerMfa.recoveryCodes[0] }, 200)
  const oldSessionCookie = (await seller.context().cookies(baseURL)).find(cookie => cookie.name === 'moda.session')
  assert.ok(oldSessionCookie, 'recovery-code sign-in creates a session cookie')
  await post(seller.request, 'auth/login', { email: sellerEmail, password }, 202)
  await post(seller.request, 'auth/mfa/challenge', { recoveryCode: sellerMfa.recoveryCodes[0] }, 401)
  await seller.getByRole('button', { name: 'Change authenticator', exact: true }).click()
  await seller.getByText('Enter an authenticator or recovery code to rotate your factor.', { exact: true }).waitFor()
  await seller.getByLabel('Authentication or recovery code', { exact: true }).fill(sellerMfa.recoveryCodes[1])
  await seller.getByLabel('Use a recovery code', { exact: true }).check()
  const changeResponse = seller.waitForResponse(response => response.url().endsWith('/api/v1/auth/mfa/change'))
  await seller.getByRole('button', { name: 'Verify', exact: true }).click()
  assert.equal((await changeResponse).status(), 200)
  await seller.getByText('Add this key to your authenticator app, then enter its code.', { exact: true }).waitFor()
  const replacementSecret = await seller.locator('.account code').first().textContent()
  const replacementCode = totp(replacementSecret)
  await seller.getByLabel('Authentication or recovery code', { exact: true }).fill(replacementCode)
  const rotateResponse = seller.waitForResponse(response => response.url().endsWith('/api/v1/auth/mfa/enrollment') &&
    response.request().method() === 'PUT')
  await seller.getByRole('button', { name: 'Verify', exact: true }).click()
  const rotated = await rotateResponse
  assert.equal(rotated.status(), 200, 'new TOTP factor is confirmed')
  assert.equal((await rotated.json()).recoveryCodes.length, 10, 'factor replacement issues fresh recovery codes')
  await seller.getByText('Save these recovery codes in a safe place. Each code can be used once.', { exact: true }).waitFor()
  await seller.getByRole('button', { name: 'Continue', exact: true }).click()
  const staleContext = await browser.newContext({ baseURL })
  await staleContext.addCookies([{ name: oldSessionCookie.name, value: oldSessionCookie.value, url: baseURL }])
  const staleSession = await (await staleContext.request.get('/api/v1/auth/session')).json()
  assert.equal(staleSession.role, null, 'factor replacement revokes prior sessions')
  await staleContext.close()

  await post(seller.request, 'seller/offers', { variantId, terms }, 200)
  const readOffers = async () => {
    const response = await publicApi.get('/api/catalog/products/' + identityProductSlug)
    assert.equal(response.status(), 200)
    return (await response.json()).variants.find(variant => variant.id === variantId).offers
  }
  assert.ok((await readOffers()).some(offer => offer.sellerId === session.sellerId))
  await application.getByLabel('Decision reason').fill('Local verification of seller suspension')
  await application.getByRole('button', { name: 'Suspend boutique' }).click()
  await application.getByText(/^Suspended ·/).waitFor()
  assert.equal((await (await seller.request.get('/api/v1/auth/session')).json()).role, null)
  assert.ok((await readOffers()).every(offer => offer.sellerId !== session.sellerId))
  await post(seller.request, 'seller/offers', { variantId, terms }, 401)
  await application.getByLabel('Decision reason').fill('Reactivate the verified boutique fixture')
  await application.getByRole('button', { name: 'Reactivate boutique', exact: true }).click()
  await application.getByText(/^Approved ·/).waitFor()
  assert.equal((await (await seller.request.get('/api/v1/auth/session')).json()).role, null,
    'reactivation keeps previously revoked sessions signed out')

  console.log('Verified account registration, email, recovery, boutique approval and suspension:', slug)
} finally {
  await browser.close()
  await publicApi.dispose()
  await customerSessionCheck?.dispose()
}
