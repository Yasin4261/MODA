import assert from 'node:assert/strict'
import { request as playwrightRequest } from 'playwright'
import { signInApi } from './mfa.mjs'

const baseURL = 'http://storefront'
const runId = process.env.MODA_TEST_SLUG
assert.ok(runId && /^[a-z0-9-]+$/.test(runId), 'Set MODA_TEST_SLUG to a unique run identifier')
const headers = { 'X-Moda-Request': '1' }
const api = await playwrightRequest.newContext({ baseURL })

try {
  await signInApi(api, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local', headers)
  const session = await (await api.get('/api/v1/auth/session')).json()
  assert.equal(session.role, 'Admin')

  const slug = runId + '-reason-' + Date.now().toString(36)
  const draft = {
    slug,
    translations: {
      tr: { name: 'Gerekçeli katalog ürünü ' + slug, category: 'Aksesuar' },
      en: { name: 'Reasoned catalog product ' + slug, category: 'Accessories' },
    },
    variants: [{ label: 'One size', active: true }],
    images: [],
    reason: 'Create the audit reason contract fixture',
  }

  const create = await api.post('/api/v1/admin/products/drafts', { headers, data: draft })
  assert.equal(create.status(), 201)
  const id = (await create.json()).id
  const createCorrelationId = create.headers()['x-correlation-id']
  assert.ok(createCorrelationId)

  const productList = await api.get('/api/v1/admin/products')
  assert.equal(productList.status(), 200)
  assert.ok((await productList.json()).items.some(item => item.id === id), 'an authorized Admin can read the product list')
  const productListCorrelationId = productList.headers()['x-correlation-id']
  assert.ok(productListCorrelationId)
  const productListAuditResponse = await api.get('/api/v1/admin/catalog/audit-events', { params: {
    actorUserId: session.id, action: 'product-list-read', correlationId: productListCorrelationId,
  } })
  assert.equal(productListAuditResponse.status(), 200)
  const productListAudit = (await productListAuditResponse.json()).items[0]
  assert.equal(productListAudit.permission, 'catalog.products.read')
  assert.equal(productListAudit.targetType, 'product-list')
  assert.equal(productListAudit.outcome, 'succeeded')
  assert.equal(productListAudit.correlationId, productListCorrelationId)

  const duplicateReason = 'Record the duplicate slug conflict'
  const duplicate = await api.post('/api/v1/admin/products/drafts', { headers, data: { ...draft, reason: duplicateReason } })
  assert.equal(duplicate.status(), 409, 'a duplicate product slug is rejected')
  const duplicateAuditResponse = await api.get('/api/v1/admin/catalog/audit-events', { params: {
    actorUserId: session.id, action: 'draft-create', targetId: slug, outcome: 'conflict',
    correlationId: duplicate.headers()['x-correlation-id'],
  } })
  assert.equal(duplicateAuditResponse.status(), 200)
  const duplicateAudit = (await duplicateAuditResponse.json()).items[0]
  assert.equal(duplicateAudit.permission, 'catalog.products.create')
  assert.equal(duplicateAudit.reason, duplicateReason)
  assert.equal(duplicateAudit.outcome, 'conflict')

  const invalidReferenceReason = 'Reject a draft that references a variant from another product'
  const invalidReference = await api.put('/api/v1/admin/products/' + id + '/draft', { headers, data: {
    ...draft,
    reason: invalidReferenceReason,
    variants: [{ id: '00000000-0000-4000-8000-000000000018', label: 'Unknown variant', active: true }],
  } })
  assert.equal(invalidReference.status(), 400, 'a draft cannot reference a variant outside its product')
  const invalidReferenceAuditResponse = await api.get('/api/v1/admin/catalog/audit-events', { params: {
    actorUserId: session.id, action: 'draft-save', targetId: id, outcome: 'invalid-reference',
    correlationId: invalidReference.headers()['x-correlation-id'],
  } })
  assert.equal(invalidReferenceAuditResponse.status(), 200)
  const invalidReferenceAudit = (await invalidReferenceAuditResponse.json()).items[0]
  assert.equal(invalidReferenceAudit.permission, 'catalog.products.edit')
  assert.equal(invalidReferenceAudit.reason, invalidReferenceReason)
  assert.equal(invalidReferenceAudit.outcome, 'invalid-reference')
  const preservedPreview = await api.get('/api/v1/admin/products/' + id + '/preview', { params: { lang: 'en' } })
  assert.equal(preservedPreview.status(), 200, 'a rejected draft reference leaves the saved draft intact')
  assert.equal((await preservedPreview.json()).name, 'Reasoned catalog product ' + slug)

  const missingTargetId = '00000000-0000-4000-8000-000000000019'
  const missingTargetReason = 'Record an archive attempt against a missing product'
  const missingTarget = await api.post('/api/v1/admin/products/' + missingTargetId + '/archive', {
    headers, data: { reason: missingTargetReason },
  })
  assert.equal(missingTarget.status(), 404)
  const missingTargetAuditResponse = await api.get('/api/v1/admin/catalog/audit-events', { params: {
    actorUserId: session.id, action: 'archive', targetId: missingTargetId, outcome: 'not-found',
    correlationId: missingTarget.headers()['x-correlation-id'],
  } })
  assert.equal(missingTargetAuditResponse.status(), 200)
  const missingTargetAudit = (await missingTargetAuditResponse.json()).items[0]
  assert.equal(missingTargetAudit.permission, 'catalog.products.publish')
  assert.equal(missingTargetAudit.reason, missingTargetReason)
  assert.equal(missingTargetAudit.outcome, 'not-found')

  const noPublishReason = await api.post('/api/v1/admin/products/' + id + '/publish', { headers, data: {} })
  assert.equal(noPublishReason.status(), 400, 'publishing a draft requires a reason')

  const saveReason = 'Update the draft for the audit reason check'
  const save = await api.put('/api/v1/admin/products/' + id + '/draft', { headers, data: {
    ...draft,
    reason: saveReason,
    translations: {
      tr: { name: 'Gerekçeli katalog ürünü güncel ' + slug, category: 'Aksesuar' },
      en: { name: 'Updated reasoned catalog product ' + slug, category: 'Accessories' },
    },
  } })
  assert.equal(save.status(), 204)
  const saveCorrelationId = save.headers()['x-correlation-id']
  assert.ok(saveCorrelationId)

  const preview = await api.get('/api/v1/admin/products/' + id + '/preview', { params: { lang: 'en' } })
  assert.equal(preview.status(), 200)
  assert.equal((await preview.json()).name, 'Updated reasoned catalog product ' + slug)
  const previewCorrelationId = preview.headers()['x-correlation-id']
  assert.ok(previewCorrelationId)
  const previewAuditResponse = await api.get('/api/v1/admin/catalog/audit-events', { params: {
    actorUserId: session.id, action: 'draft-preview', targetId: id, correlationId: previewCorrelationId,
  } })
  assert.equal(previewAuditResponse.status(), 200)
  const previewAudit = (await previewAuditResponse.json()).items[0]
  assert.equal(previewAudit.permission, 'catalog.products.read')
  assert.equal(previewAudit.targetId, id)
  assert.equal(previewAudit.outcome, 'succeeded')
  assert.equal(previewAudit.correlationId, previewCorrelationId)

  const publishReason = 'Publish the reviewed draft fixture'
  const publish = await api.post('/api/v1/admin/products/' + id + '/publish', {
    headers, data: { reason: publishReason },
  })
  assert.equal(publish.status(), 204)
  const publishCorrelationId = publish.headers()['x-correlation-id']
  assert.ok(publishCorrelationId)

  const editReason = 'Correct the product translation after review'
  const edit = await api.put('/api/v1/admin/products/' + id, { headers, data: {
    reason: editReason,
    translations: {
      tr: { name: 'Gerekçeli ürün düzeltildi ' + slug, category: 'Aksesuar' },
      en: { name: 'Corrected reasoned product ' + slug, category: 'Accessories' },
    },
  } })
  assert.equal(edit.status(), 204)
  const editCorrelationId = edit.headers()['x-correlation-id']
  assert.ok(editCorrelationId)

  const noArchiveReason = await api.post('/api/v1/admin/products/' + id + '/archive', { headers, data: {} })
  assert.equal(noArchiveReason.status(), 400, 'archiving a product requires a reason')
  const archiveReason = 'Archive the product audit fixture'
  const archive = await api.post('/api/v1/admin/products/' + id + '/archive', {
    headers, data: { reason: archiveReason },
  })
  assert.equal(archive.status(), 204)
  const archiveCorrelationId = archive.headers()['x-correlation-id']
  assert.ok(archiveCorrelationId)

  const auditResponse = await api.get('/api/v1/admin/catalog/audit-events', { params: {
    actorUserId: session.id, targetId: id, outcome: 'succeeded',
  } })
  assert.equal(auditResponse.status(), 200)
  const events = (await auditResponse.json()).items
  const byAction = new Map(events.map(event => [event.action, event]))
  for (const [action, reason, correlationId] of [
    ['draft-create', draft.reason, createCorrelationId],
    ['draft-save', saveReason, saveCorrelationId],
    ['draft-publish', publishReason, publishCorrelationId],
    ['translations-edit', editReason, editCorrelationId],
    ['archive', archiveReason, archiveCorrelationId],
  ]) {
    const event = byAction.get(action)
    assert.ok(event, action + ' audit is persisted')
    assert.equal(event.actorUserId, session.id)
    assert.equal(event.permission, action === 'draft-create' ? 'catalog.products.create' :
      action === 'draft-publish' || action === 'archive' ? 'catalog.products.publish' : 'catalog.products.edit')
    assert.equal(event.targetId, id)
    assert.equal(event.reason, reason)
    assert.equal(event.outcome, 'succeeded')
    assert.equal(event.correlationId, correlationId)
  }

  console.log('Verified required Admin Catalog reasons and persisted audit events:', slug)
} finally {
  await api.dispose()
}
