import assert from 'node:assert/strict'
import { randomUUID } from 'node:crypto'
import { chromium, request as playwrightRequest } from 'playwright'
import { signInApi } from './mfa.mjs'

const baseURL = 'http://storefront'
const runId = process.env.MODA_TEST_SLUG
assert.ok(runId && /^[a-z0-9-]+$/.test(runId), 'Set MODA_TEST_SLUG to a unique run identifier')
const headers = { 'X-Moda-Request': '1' }
const seller = await playwrightRequest.newContext({ baseURL })
const secondSeller = await playwrightRequest.newContext({ baseURL })
const admin = await playwrightRequest.newContext({ baseURL })
const operator = await playwrightRequest.newContext({ baseURL })
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })
let operatorId
let operatorPriorGrants
let operatorGrantStateChanged = false

function input({ model = 'Luna-01', color = 'Gece Mavisi', brand = 'Atelier Social', suggestedName = 'Luna Elbise', long = false } = {}) {
  return {
    brand: long ? 'B'.repeat(190) : brand,
    model: long ? 'Model-' + 'M'.repeat(220) : model,
    color: long ? 'C'.repeat(110) : color,
    category: 'Kadın giyim',
    suggestedName: long ? 'Elbise ' + 'N'.repeat(220) : suggestedName,
    suggestedDescription: 'Yumuşak dokulu, günlük kullanıma uygun butik ürünü.',
    measurementMethod: 'Ürünü düz zeminde ölçün. Değerler santimetredir.',
    variants: [{ label: 'S', measurements: [
      { key: 'chest', labelTr: 'Göğüs', labelEn: 'Chest', value: 88, unit: 'cm' },
      { key: 'length', labelTr: 'Boy', labelEn: 'Length', value: 102, unit: 'cm' },
    ] }, { label: 'M', measurements: [{ key: 'chest', labelTr: 'Göğüs', labelEn: 'Chest', value: 92, unit: 'cm' }] }],
    images: [{ url: 'https://images.example.test/boutique/luna-01.jpg', altText: 'Luna elbise ön görünüm', rightsBasis: 'brand-provided', rightsConfirmed: true }],
  }
}

async function createRequest(api, body, key = randomUUID()) {
  return api.post('/api/v1/seller/catalog-requests', { headers: { ...headers, 'Idempotency-Key': key }, data: body })
}

async function responsivePanel(page, route, heading, beforeRender) {
  for (const viewport of [
    { width: 320, height: 844, name: 'mobile' },
    { width: 768, height: 1024, name: 'tablet' },
    { width: 1440, height: 900, name: 'desktop' },
  ]) {
    await page.setViewportSize({ width: viewport.width, height: viewport.height })
    await page.goto(route, { waitUntil: 'domcontentloaded' })
    await beforeRender(page)
    await page.getByRole('heading', { level: 2, name: heading, exact: true }).waitFor()
    const size = await page.evaluate(() => ({ width: document.documentElement.scrollWidth, viewport: innerWidth }))
    assert.ok(size.width <= size.viewport, `${route} catalog request panel has horizontal overflow at ${viewport.name}: ${JSON.stringify(size)}`)
  }
}

try {
  await signInApi(seller, 'deniz', process.env.MODA_DENIZ_PASSWORD || 'deniz-local', headers)
  await signInApi(secondSeller, 'kiyi', process.env.MODA_KIYI_PASSWORD || 'kiyi-local', headers)
  await signInApi(admin, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local', headers)
  await signInApi(operator, 'operator', process.env.MODA_OPERATOR_PASSWORD || 'operator-local', headers)
  const operatorSession = await (await operator.get('/api/v1/auth/session')).json()
  assert.equal(operatorSession.role, 'Admin')
  operatorId = operatorSession.id
  const priorGrantsResponse = await admin.get(`/api/v1/admin/accounts/${operatorId}/grants`)
  assert.equal(priorGrantsResponse.status(), 200)
  operatorPriorGrants = (await priorGrantsResponse.json()).items
  operatorGrantStateChanged = true
  if (operatorPriorGrants.length > 0) {
    const reset = await admin.put(`/api/v1/admin/accounts/${operatorId}/grants`, { headers, data: {
      changes: operatorPriorGrants.map(grant => ({ capability: grant.capability, scopeType: grant.scopeType,
        scopeId: grant.scopeId, granted: false, reason: 'Reset the limited Catalog request Admin fixture' })),
    } })
    assert.equal(reset.status(), 204)
  }

  const full = input()
  const key = randomUUID()
  const first = await createRequest(seller, full, key)
  assert.equal(first.status(), 201)
  const firstRequest = await first.json()
  assert.equal(firstRequest.status, 'pending')
  assert.equal(firstRequest.revision, 0)
  assert.equal(firstRequest.images[0].rightsConfirmed, true)
  assert.equal((await admin.post(`/api/v1/admin/catalog-requests/${randomUUID()}/decisions`, {
    headers, data: { action: 'request-changes', expectedRevision: 0, reason: 'Verify a missing request returns not found.' },
  })).status(), 404, 'Admin decisions on a missing request return not found')

  const existingProduct = await (await seller.get('/api/catalog/products/canvas-tote')).json()
  const scopedRead = await admin.put(`/api/v1/admin/accounts/${operatorId}/grants`, { headers, data: { changes: [
    { capability: 'catalog.products.read', scopeType: 'product', scopeId: existingProduct.id,
      granted: true, reason: 'Verify product-scoped read cannot access global seller requests' },
  ] } })
  assert.equal(scopedRead.status(), 204)
  const operatorWithScopedRead = await (await operator.get('/api/v1/auth/session')).json()
  assert.ok(operatorWithScopedRead.adminGrants.some(grant => grant.capability === 'catalog.products.read' &&
    grant.scopeType === 'product' && grant.scopeId === existingProduct.id))
  assert.equal(operatorWithScopedRead.adminGrants.some(grant => grant.capability === 'catalog.products.read' &&
    grant.scopeType === 'global'), false)
  assert.equal(operatorWithScopedRead.adminGrants.some(grant => grant.capability === 'catalog.products.create' &&
    grant.scopeType === 'global'), false)
  assert.equal((await operator.get('/api/v1/admin/catalog-requests')).status(), 403,
    'a product-scoped Catalog read grant cannot read the global request queue')
  const deniedDecision = await operator.post(`/api/v1/admin/catalog-requests/${firstRequest.id}/decisions`, {
    headers, data: { action: 'request-changes', expectedRevision: 0, reason: 'Operator lacks global Catalog create authority.' },
  })
  assert.equal(deniedDecision.status(), 403, 'an Admin without global catalog.products.create cannot decide a request')
  const deniedAudit = await admin.get('/api/v1/admin/catalog/audit-events', { params: {
    actorUserId: operatorId, action: 'seller-request-request-changes', targetType: 'seller-catalog-request',
    targetId: firstRequest.id, outcome: 'denied',
  } })
  assert.equal(deniedAudit.status(), 200)
  assert.ok((await deniedAudit.json()).items.some(event => event.permission === 'catalog.products.create' && event.outcome === 'denied'),
    'denied Catalog request decisions are audited')

  const replay = await createRequest(seller, full, key)
  assert.equal(replay.status(), 200, 'same idempotency key and payload returns the same request')
  assert.equal((await replay.json()).id, firstRequest.id)
  const semanticReplay = await createRequest(seller, full)
  assert.equal(semanticReplay.status(), 200, 'same seller, brand, model and color are deduplicated on retry')
  assert.equal((await semanticReplay.json()).id, firstRequest.id)
  const reusedKey = await createRequest(seller, input({ color: 'Kırmızı' }), key)
  assert.equal(reusedKey.status(), 409, 'an idempotency key cannot be reused for a different payload')
  const changedDuplicate = input()
  changedDuplicate.suggestedDescription = 'Aynı ürün için değiştirilmiş açıklama.'
  assert.equal((await createRequest(seller, changedDuplicate)).status(), 409,
    'the same product identity with a changed payload is not silently collapsed')

  const similarModel = await createRequest(seller, input({ model: 'Luna-02' }))
  assert.equal(similarModel.status(), 201, 'similar model names remain distinct requests')
  const similarModelRequest = await similarModel.json()
  const similarColor = await createRequest(seller, input({ color: 'Siyah' }))
  assert.equal(similarColor.status(), 201, 'the same model in a different color remains distinct')
  const longResponse = await createRequest(seller, input({ long: true }))
  assert.equal(longResponse.status(), 201, 'long names within the documented bounds are accepted')
  const longRequest = await longResponse.json()
  assert.equal(longRequest.brand.length, 190)
  assert.equal(longRequest.model.length, 226)
  const productWithoutReliableMeasurements = input({ model: 'OneSize-' + runId })
  productWithoutReliableMeasurements.variants[0].measurements = []
  assert.equal((await createRequest(seller, productWithoutReliableMeasurements)).status(), 201,
    'a product without reliable size measurements can still be requested')

  const invalidRights = input()
  invalidRights.images[0].rightsConfirmed = false
  assert.equal((await createRequest(seller, invalidRights)).status(), 400, 'a seller must attest image usage rights')
  assert.equal((await seller.get('/api/v1/admin/catalog-requests')).status(), 403, 'seller role cannot access the Admin queue')
  assert.equal((await secondSeller.get('/api/v1/seller/catalog-requests')).status(), 200)
  const secondSellerItems = (await (await secondSeller.get('/api/v1/seller/catalog-requests')).json()).items
  assert.ok(secondSellerItems.every(item => item.sellerId !== firstRequest.sellerId), 'seller request lists are isolated')
  assert.equal((await secondSeller.put(`/api/v1/seller/catalog-requests/${firstRequest.id}`, {
    headers: { ...headers, 'Idempotency-Key': randomUUID() }, data: full,
  })).status(), 404, 'another seller cannot revise a request')
  const sameProductOtherSeller = await createRequest(secondSeller, full)
  assert.equal(sameProductOtherSeller.status(), 201, 'request identity and idempotency keys are seller-scoped')

  const corrections = await admin.post(`/api/v1/admin/catalog-requests/${firstRequest.id}/decisions`, {
    headers, data: { action: 'request-changes', expectedRevision: 0, reason: 'Lütfen ürün kodunu ve ölçüm açıklamasını doğrulayın.' },
  })
  assert.equal(corrections.status(), 204)
  const changes = (await (await seller.get('/api/v1/seller/catalog-requests')).json()).items.find(item => item.id === firstRequest.id)
  assert.equal(changes.status, 'changes_required')
  assert.equal(changes.decisionReason, 'Lütfen ürün kodunu ve ölçüm açıklamasını doğrulayın.')

  const revisedInput = input({ model: 'Luna-01-verified', color: 'Gece Mavisi' })
  revisedInput.suggestedDescription = 'Doğrulanmış model bilgisi ve ölçülerle güncellendi.'
  const revisionKey = randomUUID()
  const revision = await seller.put(`/api/v1/seller/catalog-requests/${firstRequest.id}`, {
    headers: { ...headers, 'Idempotency-Key': revisionKey }, data: revisedInput,
  })
  assert.equal(revision.status(), 200)
  assert.equal((await revision.json()).revision, 1)
  const revisionReplay = await seller.put(`/api/v1/seller/catalog-requests/${firstRequest.id}`, {
    headers: { ...headers, 'Idempotency-Key': revisionKey }, data: revisedInput,
  })
  assert.equal(revisionReplay.status(), 200, 'repeated revision saves are idempotent')
  assert.equal((await revisionReplay.json()).revision, 1)

  const secondCorrections = await admin.post(`/api/v1/admin/catalog-requests/${firstRequest.id}/decisions`, {
    headers, data: { action: 'request-changes', expectedRevision: 1, reason: 'Lütfen son model bilgisini tekrar gözden geçirin.' },
  })
  assert.equal(secondCorrections.status(), 204)
  const finalRevisionInput = input({ model: 'Luna-01-final', color: 'Gece Mavisi' })
  const finalRevisionKey = randomUUID()
  const finalRevision = await seller.put(`/api/v1/seller/catalog-requests/${firstRequest.id}`, {
    headers: { ...headers, 'Idempotency-Key': finalRevisionKey }, data: finalRevisionInput,
  })
  assert.equal(finalRevision.status(), 200)
  assert.equal((await finalRevision.json()).revision, 2)
  const delayedReplay = await seller.put(`/api/v1/seller/catalog-requests/${firstRequest.id}`, {
    headers: { ...headers, 'Idempotency-Key': revisionKey }, data: revisedInput,
  })
  assert.equal(delayedReplay.status(), 200, 'a prior revision retry remains idempotent after a later correction round')
  const delayedRevision = await delayedReplay.json()
  assert.equal(delayedRevision.revision, 2, 'replaying an old revision key never overwrites newer content')
  assert.equal(delayedRevision.model, 'Luna-01-final')

  const matchDecision = await admin.post(`/api/v1/admin/catalog-requests/${similarModelRequest.id}/decisions`, {
    headers, data: { action: 'match', expectedRevision: 0, productId: existingProduct.id, reason: 'Bu istek mevcut Canvas Tote ürün sayfasıyla aynı üründür.' },
  })
  assert.equal(matchDecision.status(), 204, 'Admin can attach a request to a published shared product')
  const matchedSellerRequests = (await (await seller.get('/api/v1/seller/catalog-requests')).json()).items
  const matched = matchedSellerRequests.find(item => item.id === similarModelRequest.id)
  assert.equal(matched.status, 'matched')
  assert.equal(matched.productId, existingProduct.id)

  const draftCandidateResponse = await createRequest(seller, input({ model: 'Atelier-draft-' + runId, color: 'Tarçın', suggestedName: 'Tarçın Keten Elbise' }))
  assert.equal(draftCandidateResponse.status(), 201)
  const draftCandidate = await draftCandidateResponse.json()
  const slug = `${runId}-${Date.now().toString(36)}-seller-request-draft`
  const draft = {
    slug,
    translations: {
      tr: { name: 'Tarçın Keten Elbise', category: 'Elbise', color: 'Tarçın', description: 'Keten karışımlı butik elbisesi.', measurementMethod: 'Düz zeminde ölçün.' },
      en: { name: 'Cinnamon Linen Dress', category: 'Dress', color: 'Cinnamon', description: 'A boutique linen blend dress.', measurementMethod: 'Measure on a flat surface.' },
    },
    variants: [{ label: 'S', active: true, measurements: [{ key: 'chest', labelTr: 'Göğüs', labelEn: 'Chest', value: 88, unit: 'cm' }] }],
    images: [{ url: 'https://images.example.test/boutique/luna-01.jpg', altText: 'Tarçın keten elbise', sortOrder: 0 }],
  }
  const draftDecisionPath = `/api/v1/admin/catalog-requests/${draftCandidate.id}/decisions`
  const draftDecisionBody = { action: 'create-draft', expectedRevision: 0, reason: 'Ürün sayfası Admin kontrolü için taslak olarak açıldı.', draft: { ...draft, reason: 'Ürün sayfası Admin kontrolü için taslak olarak açıldı.' } }
  assert.equal((await admin.post(draftDecisionPath, { headers, data: draftDecisionBody })).status(), 400,
    'an Admin must explicitly verify image rights before adding request images to a draft')
  const draftDecision = await admin.post(draftDecisionPath, {
    headers, data: { ...draftDecisionBody, imageRightsReviewed: true },
  })
  assert.equal(draftDecision.status(), 204, 'Admin creates a draft from the request without publishing it')
  const decidedDraftRequest = (await (await seller.get('/api/v1/seller/catalog-requests')).json()).items.find(item => item.id === draftCandidate.id)
  assert.equal(decidedDraftRequest.status, 'draft_created')
  assert.ok(decidedDraftRequest.productId)
  const filteredQueueResponse = await admin.get('/api/v1/admin/catalog-requests', { params: { status: 'draft_created', page: 0, limit: 50 } })
  assert.equal(filteredQueueResponse.status(), 200)
  const filteredQueue = await filteredQueueResponse.json()
  assert.ok(filteredQueue.items.length > 0 && filteredQueue.items.every(item => item.status === 'draft_created'))
  assert.equal(filteredQueue.hasMore, false)
  assert.equal((await seller.get(`/api/catalog/products/${slug}`)).status(), 404, 'request decisions never publish a product')
  assert.equal((await seller.post('/api/v1/admin/catalog-requests/' + draftCandidate.id + '/decisions', { headers, data: { action: 'create-draft' } })).status(), 403,
    'seller role cannot create or publish the Admin draft')

  const queuePageFixtures = []
  const queuePageStamp = Date.now().toString(36)
  for (let index = 0; index < 51; index++) {
    const response = await createRequest(seller, input({
      brand: `Catalog Queue Page ${runId} ${queuePageStamp}`,
      model: `Page-${index}`,
      color: 'Krem',
      suggestedName: `Catalog queue page fixture ${index}`,
    }))
    assert.equal(response.status(), 201, `queue pagination fixture ${index} is created`)
    queuePageFixtures.push(await response.json())
  }

  const boundaryRequestResponse = await createRequest(seller, input({
    brand: 'Catalog Queue ' + runId, model: 'Status-boundary-' + Date.now().toString(36), color: 'Krem',
  }))
  assert.equal(boundaryRequestResponse.status(), 201)
  const boundaryRequest = await boundaryRequestResponse.json()
  const boundaryDecision = await admin.post(`/api/v1/admin/catalog-requests/${boundaryRequest.id}/decisions`, {
    headers, data: { action: 'request-changes', expectedRevision: 0, reason: 'Verify the changes-required queue status boundary.' },
  })
  assert.equal(boundaryDecision.status(), 204)
  const pendingQueue = await admin.get('/api/v1/admin/catalog-requests', { params: { status: 'pending', limit: 1 } })
  assert.equal(pendingQueue.status(), 200)
  const pendingItems = (await pendingQueue.json()).items
  assert.equal(pendingItems.length, 1, 'queue limit bounds the returned pending page')
  assert.equal(pendingItems[0].status, 'pending')
  const changesQueue = await admin.get('/api/v1/admin/catalog-requests', { params: { status: 'changes_required', limit: 100 } })
  assert.equal(changesQueue.status(), 200)
  const changesItems = (await changesQueue.json()).items
  assert.ok(changesItems.some(item => item.id === boundaryRequest.id))
  assert.ok(changesItems.every(item => item.status === 'changes_required'), 'status filters do not leak other queue states')
  const pendingPage0Response = await admin.get('/api/v1/admin/catalog-requests', { params: { status: 'pending', page: 0, limit: 50 } })
  assert.equal(pendingPage0Response.status(), 200)
  const pendingPage0 = await pendingPage0Response.json()
  assert.equal(pendingPage0.page, 0)
  assert.equal(pendingPage0.limit, 50)
  assert.equal(pendingPage0.items.length, 50, 'the first page returns the requested page size when more records exist')
  assert.equal(pendingPage0.hasMore, true, 'the first page signals the available second page')
  assert.ok(pendingPage0.items.every(item => item.status === 'pending'))
  const pendingPage1Response = await admin.get('/api/v1/admin/catalog-requests', { params: { status: 'pending', page: 1, limit: 50 } })
  assert.equal(pendingPage1Response.status(), 200)
  const pendingPage1 = await pendingPage1Response.json()
  assert.equal(pendingPage1.page, 1)
  assert.equal(pendingPage1.limit, 50)
  assert.ok(pendingPage1.items.length > 0, 'the queue returns real records on its second page')
  assert.ok(pendingPage1.items.every(item => item.status === 'pending'), 'the status filter also applies on later pages')
  const firstPageIds = new Set(pendingPage0.items.map(item => item.id))
  assert.ok(pendingPage1.items.every(item => !firstPageIds.has(item.id)), 'second-page records do not repeat first-page records')
  assert.equal(new Set(queuePageFixtures.map(item => item.id)).size, 51,
    'more than one full page of unique pending fixtures was created')
  const draftQueue = await admin.get('/api/v1/admin/catalog-requests', { params: { status: 'draft_created', limit: 100 } })
  assert.equal(draftQueue.status(), 200)
  assert.ok((await draftQueue.json()).items.some(item => item.id === draftCandidate.id))
  assert.equal((await admin.get('/api/v1/admin/catalog-requests', { params: { status: 'unknown' } })).status(), 400)

  const adminSession = await (await admin.get('/api/v1/auth/session')).json()
  const audit = await admin.get('/api/v1/admin/catalog/audit-events', { params: {
    actorUserId: adminSession.id, action: 'seller-request-request-changes', targetType: 'seller-catalog-request', targetId: firstRequest.id,
  } })
  assert.equal(audit.status(), 200)
  assert.ok((await audit.json()).items.some(event => event.outcome === 'succeeded'), 'Admin decisions write to the Catalog audit log')

  const queueReadGrant = await admin.put(`/api/v1/admin/accounts/${operatorId}/grants`, { headers, data: { changes: [
    { capability: 'catalog.products.read', scopeType: 'global', scopeId: '*', granted: true,
      reason: 'Verify the request queue is usable by a read-only Admin' },
  ] } })
  assert.equal(queueReadGrant.status(), 204)
  const readOnlyAdminState = await operator.storageState()
  const readOnlyAdminContext = await browser.newContext({ baseURL, viewport: { width: 320, height: 844 }, storageState: readOnlyAdminState })
  await readOnlyAdminContext.addInitScript(() => localStorage.setItem('moda.language', 'en'))
  const readOnlyAdminPage = await readOnlyAdminContext.newPage()
  await readOnlyAdminPage.goto('/admin', { waitUntil: 'domcontentloaded' })
  const readOnlyRequestCard = readOnlyAdminPage.locator('.catalog-request-card')
    .filter({ hasText: `${firstRequest.brand} · ${finalRevisionInput.model} · ${firstRequest.color} · ${firstRequest.category}` })
    .filter({ hasText: firstRequest.sellerId })
  await readOnlyRequestCard.getByRole('heading', { name: firstRequest.suggestedName, exact: true }).waitFor()
  await readOnlyRequestCard.getByText('You can view requests, but do not have permission to decide them.', { exact: true }).waitFor()
  for (const action of ['Link existing product', 'Create Admin draft', 'Request corrections'])
    assert.equal(await readOnlyAdminPage.getByRole('button', { name: action, exact: true }).count(), 0,
      `read-only Admin does not see the ${action} action`)
  await readOnlyAdminContext.close()

  const sellerState = await seller.storageState()
  const adminState = await admin.storageState()
  for (const viewport of [{ width: 320, height: 844 }, { width: 768, height: 1024 }, { width: 1440, height: 900 }]) {
    const sellerContext = await browser.newContext({ baseURL, viewport, storageState: sellerState })
    await sellerContext.addInitScript(() => localStorage.setItem('moda.language', 'en'))
    const sellerPage = await sellerContext.newPage()
    await sellerPage.goto('/seller', { waitUntil: 'domcontentloaded' })
    await sellerPage.getByRole('button', { name: 'Request catalog products', exact: true }).click()
    await sellerPage.getByRole('heading', { level: 2, name: 'Product catalog request', exact: true }).waitFor()
    await sellerPage.getByRole('searchbox', { name: 'Product name, category, or color' }).fill('No shared item ' + runId)
    await sellerPage.getByRole('button', { name: 'Search catalog', exact: true }).click()
    await sellerPage.getByRole('button', { name: 'Create a product request', exact: true }).waitFor()
    await sellerPage.getByRole('button', { name: 'Create a product request', exact: true }).click()
    await sellerPage.getByRole('heading', { name: 'Create a product request', exact: true }).waitFor()
    const sellerSize = await sellerPage.evaluate(() => ({ width: document.documentElement.scrollWidth, viewport: innerWidth }))
    assert.ok(sellerSize.width <= sellerSize.viewport, `Seller request form overflows at ${viewport.width}px`)
    if (viewport.width === 320) {
      await sellerPage.getByLabel('Brand', { exact: true }).fill('Mobile Atelier ' + runId)
      await sellerPage.getByLabel('Model / product code', { exact: true }).fill('Mobile-01')
      await sellerPage.getByLabel('Color', { exact: true }).fill('Indigo')
      await sellerPage.getByLabel('Category', { exact: true }).fill('Dress')
      await sellerPage.getByLabel('Suggested product name', { exact: true }).fill('Mobile request ' + runId)
      await sellerPage.getByLabel('Suggested description', { exact: true }).fill('A synthetic mobile catalog request.')
      await sellerPage.getByLabel('Measurement notes', { exact: true }).fill('Size measurements are in centimeters.')
      await sellerPage.getByLabel('Size', { exact: true }).fill('M')
      await sellerPage.getByLabel('HTTPS image URL', { exact: true }).fill('https://images.example.test/mobile/' + runId + '.jpg')
      await sellerPage.getByLabel('Image description', { exact: true }).fill('Front view of a synthetic dress')
      await sellerPage.getByLabel('I have permission to use this image in the product catalog.', { exact: true }).check()
      const mobileSubmission = sellerPage.waitForResponse(response => new URL(response.url()).pathname === '/api/v1/seller/catalog-requests' &&
        response.request().method() === 'POST')
      await sellerPage.getByRole('button', { name: 'Send request', exact: true }).click()
      const mobileRequestResponse = await mobileSubmission
      assert.equal(mobileRequestResponse.status(), 201, 'a seller can complete the product request at mobile width')
      assert.equal((await mobileRequestResponse.json()).status, 'pending')
    }
    await sellerContext.close()

    const adminContext = await browser.newContext({ baseURL, viewport, storageState: adminState })
    await adminContext.addInitScript(() => localStorage.setItem('moda.language', 'en'))
    const adminPage = await adminContext.newPage()
    await adminPage.goto('/admin', { waitUntil: 'domcontentloaded' })
    await adminPage.getByRole('heading', { level: 2, name: 'Product requests', exact: true }).waitFor()
    await adminPage.getByText(longRequest.suggestedName, { exact: true }).waitFor()
    await adminPage.getByLabel('Status filter').selectOption('draft_created')
    await adminPage.getByText(draftCandidate.suggestedName, { exact: true }).waitFor()
    assert.equal(await adminPage.getByLabel('Status filter').inputValue(), 'draft_created')
    const adminSize = await adminPage.evaluate(() => ({ width: document.documentElement.scrollWidth, viewport: innerWidth }))
    assert.ok(adminSize.width <= adminSize.viewport, `Admin request queue overflows at ${viewport.width}px`)
    await adminContext.close()
  }

  console.log('Verified seller catalog requests: idempotency, precise dedupe, distinct variants, isolation, rights, revisions, Admin matching/drafts/audit and responsive layouts.')
} finally {
  if (operatorGrantStateChanged && operatorId && operatorPriorGrants) {
    const activeGrantsResponse = await admin.get(`/api/v1/admin/accounts/${operatorId}/grants`)
    if (activeGrantsResponse.ok()) {
      const activeGrants = (await activeGrantsResponse.json()).items
      const priorKeys = new Set(operatorPriorGrants.map(grant => `${grant.capability}|${grant.scopeType}|${grant.scopeId}`))
      const activeKeys = new Set(activeGrants.map(grant => `${grant.capability}|${grant.scopeType}|${grant.scopeId}`))
      const changes = [
        ...activeGrants.filter(grant => !priorKeys.has(`${grant.capability}|${grant.scopeType}|${grant.scopeId}`))
          .map(grant => ({ capability: grant.capability, scopeType: grant.scopeType, scopeId: grant.scopeId,
            granted: false, reason: 'Restore the limited Catalog request Admin fixture' })),
        ...operatorPriorGrants.filter(grant => !activeKeys.has(`${grant.capability}|${grant.scopeType}|${grant.scopeId}`))
          .map(grant => ({ capability: grant.capability, scopeType: grant.scopeType, scopeId: grant.scopeId,
            granted: true, reason: 'Restore the prior Admin integration fixture grants' })),
      ]
      if (changes.length > 0) {
        const restored = await admin.put(`/api/v1/admin/accounts/${operatorId}/grants`, { headers, data: { changes } })
        assert.equal(restored.status(), 204, 'restore prior limited Admin grants after Catalog request checks')
      }
    }
  }
  await seller.dispose()
  await secondSeller.dispose()
  await admin.dispose()
  await operator.dispose()
  await browser.close()
}
