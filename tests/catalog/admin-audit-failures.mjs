import assert from 'node:assert/strict'
import { randomUUID } from 'node:crypto'
import { request as playwrightRequest } from 'playwright'
import { signInApi } from './mfa.mjs'

const baseURL = 'http://storefront'
const runId = process.env.MODA_TEST_SLUG
assert.ok(runId && /^[a-z0-9-]+$/.test(runId), 'Set MODA_TEST_SLUG to a unique run identifier')
const headers = { 'X-Moda-Request': '1' }
const api = await playwrightRequest.newContext({ baseURL })
let adminSession
let sellerId

async function readAudit({ action, outcome, targetId, correlationId }) {
  const response = await api.get('/api/v1/admin/audit-events', { params: {
    actorUserId: adminSession.id, action, outcome, targetId, correlationId,
  } })
  assert.equal(response.status(), 200, 'Identity audit search accepts outcome ' + outcome)
  const item = (await response.json()).items[0]
  assert.ok(item, `${action} ${outcome} audit event is searchable`)
  assert.equal(item.actorUserId, adminSession.id)
  assert.equal(item.targetId, targetId)
  assert.equal(item.correlationId, correlationId)
  assert.equal(item.outcome, outcome)
  return item
}

try {
  await signInApi(api, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local', headers)
  adminSession = await (await api.get('/api/v1/auth/session')).json()
  assert.equal(adminSession.role, 'Admin')

  const oversizedSellerId = 's'.repeat(65)
  const oversizedSellerResponse = await api.post('/api/v1/admin/sellers/' + oversizedSellerId + '/suspension', {
    headers, data: { reason: 'Exercise the seller ID length boundary' },
  })
  assert.equal(oversizedSellerResponse.status(), 400, 'oversized seller IDs are rejected before audit writes')
  const oversizedAccountId = 'u'.repeat(451)
  const oversizedAccountResponse = await api.put('/api/v1/admin/accounts/' + oversizedAccountId + '/grants', {
    headers, data: { changes: [] },
  })
  assert.equal(oversizedAccountResponse.status(), 400, 'oversized account IDs are rejected before audit writes')

  const missingApplicationId = randomUUID()
  const missingApplicationReason = 'Record an authorized decision against a missing application'
  const missingApplication = await api.post('/api/v1/admin/seller-applications/' + missingApplicationId + '/decisions', {
    headers, data: { decision: 'approve', reason: missingApplicationReason },
  })
  assert.equal(missingApplication.status(), 404)
  const missingApplicationAudit = await readAudit({
    action: 'application-decision', outcome: 'not-found', targetId: missingApplicationId,
    correlationId: missingApplication.headers()['x-correlation-id'],
  })
  assert.equal(missingApplicationAudit.permission, 'identity.sellers.decide')
  assert.equal(missingApplicationAudit.reason, missingApplicationReason)

  const operatorApi = await playwrightRequest.newContext({ baseURL })
  try {
    await signInApi(operatorApi, 'operator', process.env.MODA_OPERATOR_PASSWORD || 'operator-local', headers)
    const operatorSession = await (await operatorApi.get('/api/v1/auth/session')).json()
    assert.equal(operatorSession.role, 'Admin')
    const missingSellerScope = 'missing-' + runId + '-' + Date.now().toString(36)
    const invalidScopeReason = 'Reject a grant that references an unknown seller scope'
    const invalidScopeGrant = await api.put('/api/v1/admin/accounts/' + operatorSession.id + '/grants', { headers, data: {
      changes: [{ capability: 'identity.sellers.read', scopeType: 'seller', scopeId: missingSellerScope,
        granted: true, reason: invalidScopeReason }],
    } })
    assert.equal(invalidScopeGrant.status(), 400)
    const invalidScopeAudit = await readAudit({
      action: 'grant-change-invalid-reference', outcome: 'invalid-reference', targetId: missingSellerScope,
      correlationId: invalidScopeGrant.headers()['x-correlation-id'],
    })
    assert.equal(invalidScopeAudit.permission, 'identity.grants.manage')
    assert.equal(invalidScopeAudit.reason, invalidScopeReason)
  } finally {
    await operatorApi.dispose()
  }

  const stamp = Date.now().toString(36)
  const sellerSlug = 'audit-failure-' + runId + '-' + stamp
  const registration = await api.post('/api/v1/auth/sellers/register', { headers, data: {
    email: 'audit-' + runId + '-' + stamp + '@example.test',
    password: 'Local-fixture-password-1!',
    displayName: 'Audit Fixture Owner',
    boutiqueName: 'Audit Fixture ' + stamp,
    slug: sellerSlug,
    description: 'Temporary integration fixture for Admin failure audit coverage.',
    city: 'Istanbul',
  } })
  assert.equal(registration.status(), 201, 'a fresh pending seller application can be registered')
  const application = await registration.json()
  sellerId = application.sellerId

  const approvalReason = 'Approve the Admin failure-audit fixture'
  const approval = await api.post('/api/v1/admin/seller-applications/' + application.applicationId + '/decisions', {
    headers, data: { decision: 'approve', reason: approvalReason },
  })
  assert.equal(approval.status(), 204)
  const duplicateDecisionReason = 'Record the repeated decision for the approved application'
  const duplicateDecision = await api.post('/api/v1/admin/seller-applications/' + application.applicationId + '/decisions', {
    headers, data: { decision: 'approve', reason: duplicateDecisionReason },
  })
  assert.equal(duplicateDecision.status(), 409)
  const duplicateDecisionAudit = await readAudit({
    action: 'application-decision', outcome: 'conflict', targetId: application.applicationId,
    correlationId: duplicateDecision.headers()['x-correlation-id'],
  })
  assert.equal(duplicateDecisionAudit.permission, 'identity.sellers.decide')
  assert.equal(duplicateDecisionAudit.reason, duplicateDecisionReason)

  const suspensionReason = 'Suspend the Admin failure-audit fixture'
  const suspension = await api.post('/api/v1/admin/sellers/' + sellerId + '/suspension', {
    headers, data: { reason: suspensionReason },
  })
  assert.equal(suspension.status(), 204)
  const duplicateSuspensionReason = 'Record a second suspension attempt'
  const duplicateSuspension = await api.post('/api/v1/admin/sellers/' + sellerId + '/suspension', {
    headers, data: { reason: duplicateSuspensionReason },
  })
  assert.equal(duplicateSuspension.status(), 409)
  const duplicateSuspensionAudit = await readAudit({
    action: 'seller-suspension', outcome: 'conflict', targetId: sellerId,
    correlationId: duplicateSuspension.headers()['x-correlation-id'],
  })
  assert.equal(duplicateSuspensionAudit.permission, 'identity.sellers.status')
  assert.equal(duplicateSuspensionAudit.reason, duplicateSuspensionReason)
  assert.equal((await (await api.get('/api/v1/admin/sellers/' + sellerId)).json()).status, 'Suspended',
    'a conflicting repeat does not change the seller state')

  const reactivationReason = 'Reactivate the Admin failure-audit fixture'
  const reactivation = await api.post('/api/v1/admin/sellers/' + sellerId + '/reactivation', {
    headers, data: { reason: reactivationReason },
  })
  assert.equal(reactivation.status(), 204)
  const duplicateReactivationReason = 'Record a second reactivation attempt'
  const duplicateReactivation = await api.post('/api/v1/admin/sellers/' + sellerId + '/reactivation', {
    headers, data: { reason: duplicateReactivationReason },
  })
  assert.equal(duplicateReactivation.status(), 409)
  const duplicateReactivationAudit = await readAudit({
    action: 'seller-reactivation', outcome: 'conflict', targetId: sellerId,
    correlationId: duplicateReactivation.headers()['x-correlation-id'],
  })
  assert.equal(duplicateReactivationAudit.permission, 'identity.sellers.status')
  assert.equal(duplicateReactivationAudit.reason, duplicateReactivationReason)
  assert.equal((await (await api.get('/api/v1/admin/sellers/' + sellerId)).json()).status, 'Approved',
    'a conflicting repeat does not change the seller state')

  const missingSellerId = 'missing-' + runId + '-' + stamp
  const missingSellerReason = 'Record an authorized suspension against a missing seller'
  const missingSeller = await api.post('/api/v1/admin/sellers/' + missingSellerId + '/suspension', {
    headers, data: { reason: missingSellerReason },
  })
  assert.equal(missingSeller.status(), 404)
  const missingSellerAudit = await readAudit({
    action: 'seller-suspension', outcome: 'not-found', targetId: missingSellerId,
    correlationId: missingSeller.headers()['x-correlation-id'],
  })
  assert.equal(missingSellerAudit.permission, 'identity.sellers.status')
  assert.equal(missingSellerAudit.reason, missingSellerReason)

  console.log('Verified durable Identity Admin conflict, not-found, and invalid-reference audits:', runId)
} finally {
  if (sellerId && adminSession) {
    const seller = await api.get('/api/v1/admin/sellers/' + sellerId).catch(() => null)
    if (seller?.ok() && (await seller.json()).status === 'Suspended') {
      await api.post('/api/v1/admin/sellers/' + sellerId + '/reactivation', {
        headers, data: { reason: 'Restore the Admin failure-audit test fixture' },
      }).catch(() => null)
    }
  }
  await api.dispose()
}
