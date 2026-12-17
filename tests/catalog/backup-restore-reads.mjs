import { readFile } from 'node:fs/promises'

const fixturePaths = {
  product: '/teststate/product-details-social.json',
  campaign: '/teststate/social-links.json',
  order: '/teststate/pilot-restart.json',
}

async function readFixture(name) {
  try {
    return JSON.parse(await readFile(fixturePaths[name], 'utf8'))
  } catch {
    throw new Error(`Missing or invalid synthetic restore fixture: ${fixturePaths[name]}`)
  }
}

function requireValue(condition, message) {
  if (!condition) throw new Error(message)
}

function isUuid(value) {
  return typeof value === 'string' &&
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value)
}

async function loadFixtures() {
  const [product, campaign, pilot] = await Promise.all([
    readFixture('product'), readFixture('campaign'), readFixture('order'),
  ])
  const fulfillment = pilot.fulfillment

  requireValue(typeof product.slug === 'string' && product.slug.length > 0 && isUuid(product.productId),
    'Catalog fixture has no product slug or ID')
  requireValue(product.variants && ['S', 'M'].every(label => {
    const variant = product.variants[label]
    return isUuid(variant?.variantId) && isUuid(variant?.denizOfferId) && isUuid(variant?.kiyiOfferId)
  }), 'Catalog fixture is missing synthetic S/M variants or boutique offers')
  requireValue(isUuid(campaign.linkId), 'Promotions fixture has no campaign ID')
  const campaignCounters = [
    'productPageLoads', 'successfulCartAdds', 'quotesCreated', 'paymentAttemptsStarted',
    'paymentAttemptsFailed', 'paymentAttemptsCaptured', 'confirmedOrders',
  ]
  requireValue(campaignCounters.every(key => Number.isInteger(campaign[key]) && campaign[key] >= 0) &&
    campaign.confirmedOrders > 0 && campaign.categoryId && typeof campaign.categoryName === 'string' &&
    Array.isArray(campaign.purchasedBoutiques) && campaign.purchasedBoutiques.length > 0 &&
    Array.isArray(campaign.fitVariants),
  'Promotions fixture has no captured campaign conversion')
  requireValue(isUuid(fulfillment?.orderId) && isUuid(fulfillment?.paymentAttemptId) &&
    isUuid(fulfillment?.returnRequestId), 'Checkout, Payments, or Fulfillment fixture IDs are missing')
  requireValue(isUuid(fulfillment?.sellerOrderIds?.deniz) && isUuid(fulfillment?.sellerOrderIds?.kiyi),
    'Fulfillment fixture is missing a boutique order ID')

  return { product, campaign, fulfillment }
}

async function requestJson(baseUrl, path, { method = 'GET', headers = {}, body } = {}) {
  let response
  try {
    response = await fetch(new URL(path, baseUrl), {
      method,
      headers: {
        Accept: 'application/json',
        ...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
        ...headers,
      },
      ...(body === undefined ? {} : { body: JSON.stringify(body) }),
      signal: AbortSignal.timeout(10_000),
    })
  } catch {
    throw new Error(`${method} ${path} could not reach the temporary application`)
  }

  if (!response.ok) throw new Error(`${method} ${path} returned HTTP ${response.status}`)
  try {
    return await response.json()
  } catch {
    throw new Error(`${method} ${path} did not return valid JSON`)
  }
}

function requireServiceKey(value, name) {
  requireValue(typeof value === 'string' && value.length > 0, `${name} is required for the restored app read`)
  return value
}

async function verifyCatalog(baseUrl, fixtures) {
  const expected = Object.entries(fixtures.product.variants).map(([label, variant]) => ({
    label, id: variant.variantId,
  }))
  const result = await requestJson(baseUrl, '/internal/v1/catalog/variants', {
    method: 'POST',
    headers: {
      'X-Service-Key': requireServiceKey(process.env.CHECKOUT_KEY, 'CHECKOUT_KEY'),
      'X-Moda-Request': '1',
    },
    body: { ids: expected.map(variant => variant.id), lang: 'en' },
  })
  requireValue(Array.isArray(result.items) && result.items.length === expected.length,
    'Catalog restored read did not return every synthetic variant')
  for (const variant of expected) {
    const item = result.items.find(candidate => candidate.variantId === variant.id)
    requireValue(item?.variantLabel === variant.label && typeof item.productName === 'string',
      `Catalog restored read did not return the synthetic ${variant.label} variant`)
  }
}

async function verifyInventory(baseUrl, fixtures) {
  const expected = Object.entries(fixtures.product.variants).flatMap(([label, variant]) => [
    { id: variant.denizOfferId, variantId: variant.variantId, sellerId: 'deniz', label },
    { id: variant.kiyiOfferId, variantId: variant.variantId, sellerId: 'kiyi', label },
  ])
  const result = await requestJson(baseUrl, '/internal/v1/offers/lookup', {
    method: 'POST',
    headers: { 'X-Service-Key': requireServiceKey(process.env.INVENTORY_KEY, 'INVENTORY_KEY') },
    body: { offerIds: expected.map(offer => offer.id) },
  })
  requireValue(Array.isArray(result.offers) && result.offers.length === expected.length &&
    Array.isArray(result.notFoundOfferIds) && result.notFoundOfferIds.length === 0,
  'Inventory restored read did not return every synthetic boutique offer')
  for (const expectedOffer of expected) {
    const offer = result.offers.find(candidate => candidate.id === expectedOffer.id)
    requireValue(offer?.variantId === expectedOffer.variantId && offer?.sellerId === expectedOffer.sellerId,
      `Inventory restored read returned the wrong synthetic ${expectedOffer.label} offer`)
  }
}

async function verifyIdentity(baseUrl) {
  const result = await requestJson(baseUrl, '/internal/sellers/active', {
    method: 'POST',
    headers: { 'X-Service-Key': requireServiceKey(process.env.IDENTITY_KEY, 'IDENTITY_KEY') },
    body: { ids: ['deniz', 'kiyi'] },
  })
  requireValue(Array.isArray(result.ids) && result.ids.length === 2 &&
    ['deniz', 'kiyi'].every(id => result.ids.includes(id)),
  'Identity restored read did not return both approved synthetic boutique IDs')
}

async function verifyCheckout(baseUrl, fixtures) {
  const result = await requestJson(baseUrl, '/internal/v1/campaign-conversions', {
    method: 'POST',
    headers: {
      'X-Moda-Checkout-Promotions-Key': requireServiceKey(
        process.env.CHECKOUT_PROMOTIONS_KEY, 'CHECKOUT_PROMOTIONS_KEY'),
      'X-Moda-Request': '1',
    },
    body: { campaignIds: [fixtures.campaign.linkId] },
  })
  requireValue(Array.isArray(result.items), 'Checkout restored read did not return campaign aggregates')
  const conversion = result.items.find(item => item.campaignId === fixtures.campaign.linkId)
  requireValue(conversion?.confirmedOrders === fixtures.campaign.confirmedOrders &&
    conversion?.successfulCartAdds === fixtures.campaign.successfulCartAdds &&
    conversion?.quotesCreated === fixtures.campaign.quotesCreated &&
    conversion?.paymentAttemptsStarted === fixtures.campaign.paymentAttemptsStarted &&
    conversion?.paymentAttemptsFailed === fixtures.campaign.paymentAttemptsFailed &&
    conversion?.paymentAttemptsCaptured === fixtures.campaign.paymentAttemptsCaptured,
  'Checkout restored read did not match the synthetic campaign conversion snapshot')
  for (const expected of fixtures.campaign.purchasedBoutiques) {
    const boutique = conversion.purchasedBoutiques?.find(item => item.sellerId === expected.sellerId)
    requireValue(boutique?.confirmedOrders === expected.confirmedOrders,
      'Checkout restored read did not match the synthetic purchased-boutique count')
  }
  requireValue(conversion.purchasedBoutiques?.length === fixtures.campaign.purchasedBoutiques.length,
    'Checkout restored read returned unexpected purchased boutiques')
}

async function verifyPayments(baseUrl, fixtures) {
  const fulfillment = fixtures.fulfillment
  const attempt = await requestJson(baseUrl,
    `/internal/v1/attempts/${fulfillment.paymentAttemptId}`, {
      headers: { 'X-Service-Key': requireServiceKey(process.env.PAYMENTS_KEY, 'PAYMENTS_KEY') },
    })
  requireValue(attempt.orderId === fulfillment.orderId && attempt.status === 'captured',
    'Payments restored read did not return the captured synthetic order attempt')
  const sellerSplits = attempt.sellerSplits ?? []
  const sellerOrderIds = new Set(sellerSplits.map(split => split.sellerOrderId))
  requireValue(sellerOrderIds.has(fulfillment.sellerOrderIds.deniz) &&
    sellerOrderIds.has(fulfillment.sellerOrderIds.kiyi) && sellerSplits.length === 2,
  'Payments restored read did not return both synthetic boutique splits')
}

async function verifyFulfillment(baseUrl, fixtures) {
  const review = await requestJson(baseUrl,
    `/internal/v1/orders/${fixtures.fulfillment.orderId}/return-review`, {
      headers: { 'X-Service-Key': requireServiceKey(process.env.FULFILLMENT_KEY, 'FULFILLMENT_KEY') },
    })
  requireValue(review.orderId === fixtures.fulfillment.orderId && review.returnReviewRequired === true,
    'Fulfillment restored read did not find the synthetic order return request')

  const headers = {
    'X-Service-Key': requireServiceKey(process.env.FULFILLMENT_KEY, 'FULFILLMENT_KEY'),
    'X-Moda-Fulfillment-Admin-Key': requireServiceKey(
      process.env.FULFILLMENT_ADMIN_KEY, 'FULFILLMENT_ADMIN_KEY'),
    'X-Moda-Request': '1',
    'X-Moda-Admin-Id': 'backup-restore-rehearsal',
    'X-Moda-Admin-Actor-Type': 'admin',
    'X-Moda-Admin-Capability': 'fulfillment.returns.read',
    'X-Moda-Case-Reference': 'backup-restore',
    'X-Moda-Reason-Code': 'synthetic_return_review',
    'X-Correlation-ID': `backup-restore-${fixtures.fulfillment.returnRequestId}`,
  }
  let cursor = null
  let restoredReturn = null
  for (let pageNumber = 0; pageNumber < 20 && !restoredReturn; pageNumber++) {
    const query = new URLSearchParams({ limit: '50' })
    if (cursor) query.set('cursor', cursor)
    const page = await requestJson(baseUrl,
      `/internal/v1/admin/return-requests?${query.toString()}`, { headers })
    requireValue(Array.isArray(page.items), 'Fulfillment restored return queue returned an invalid page')
    restoredReturn = page.items.find(item => item.returnRequestId === fixtures.fulfillment.returnRequestId)
    if (restoredReturn || !page.nextCursor) break
    requireValue(typeof page.nextCursor === 'string' && page.nextCursor.length > 0,
      'Fulfillment restored return queue returned an invalid cursor')
    cursor = page.nextCursor
  }
  requireValue(restoredReturn?.returnRequestId === fixtures.fulfillment.returnRequestId &&
    restoredReturn.orderId === fixtures.fulfillment.orderId,
  'Fulfillment restored read did not return the exact synthetic return-request ID and order ID')
}

async function verifyPromotions(baseUrl, fixtures) {
  const expectedLink = fixtures.campaign
  const sellerOffer = fixtures.product.variants.M.denizOfferId
  let cursor = null
  let link = null

  for (let pageNumber = 0; pageNumber < 20 && !link; pageNumber++) {
    const path = '/internal/v1/sellers/deniz/share-links' +
      (cursor ? `?cursor=${encodeURIComponent(cursor)}` : '')
    const page = await requestJson(baseUrl, path, {
      headers: { 'X-Service-Key': requireServiceKey(process.env.PROMOTIONS_KEY, 'PROMOTIONS_KEY') },
    })
    requireValue(Array.isArray(page.items), 'Promotions restored read returned an invalid seller report')
    link = page.items.find(item => item.id === expectedLink.linkId)
    if (link || !page.hasMore) break
    requireValue(typeof page.nextCursor === 'string' && page.nextCursor.length > 0,
      'Promotions restored read could not continue to the synthetic share link')
    cursor = page.nextCursor
  }

  requireValue(link !== null, 'Promotions restored read did not find the synthetic share link')
  requireValue(link.offerId === sellerOffer && link.variantId === fixtures.product.variants.M.variantId &&
    link.productSlug === fixtures.product.slug && link.channel === 'instagram' && link.code === null,
  'Promotions restored read did not match the synthetic share-link record')
  requireValue(link.productPageLoads === expectedLink.productPageLoads &&
    link.categoryId === expectedLink.categoryId && link.categoryName === expectedLink.categoryName,
  'Promotions restored read did not match the synthetic campaign-owned aggregates')

  const expectedFitVariants = (expectedLink.fitVariants ?? []).filter(item =>
    Object.values(fixtures.product.variants).some(variant => variant.variantId === item.variantId))
  for (const expected of expectedFitVariants) {
    const actual = (link.fitVariants ?? []).find(item => item.variantId === expected.variantId)
    requireValue(actual?.variantLabel === expected.variantLabel &&
      actual?.sizeSelections === expected.sizeSelections &&
      actual?.measurementGuideOpens === expected.measurementGuideOpens,
    'Promotions restored read did not match a synthetic fit aggregate')
  }
  requireValue(expectedFitVariants.length === 2,
    'Promotions fixture is missing the S/M fit aggregate snapshots')
}

async function verifyEngagement(baseUrl, fixtures) {
  const page = await requestJson(baseUrl, '/internal/v1/customers/backup-restore-favorites/favorites', {
    headers: { 'X-Service-Key': requireServiceKey(process.env.ENGAGEMENT_KEY, 'ENGAGEMENT_KEY') },
  })
  requireValue(Array.isArray(page.productIds) && page.productIds.includes(fixtures.product.productId),
    'Engagement restored read did not find the synthetic favorite')
}

async function main() {
  const mode = process.argv[2]
  const fixtures = await loadFixtures()
  if (mode === 'validate') {
    console.log('Validated the synthetic backup-restore read fixtures.')
    return
  }

  const baseUrl = process.argv[3]
  requireValue(['api', 'inventory', 'identity', 'checkout', 'payments', 'fulfillment', 'promotions', 'engagement'].includes(mode),
    'Unknown backup-restore app service')
  requireValue(typeof baseUrl === 'string' && /^http:\/\/\d+\.\d+\.\d+\.\d+:8080$/.test(baseUrl),
    'Temporary app base URL must be a Compose-network IPv4 address on port 8080')

  const verify = {
    api: verifyCatalog,
    inventory: verifyInventory,
    identity: verifyIdentity,
    checkout: verifyCheckout,
    payments: verifyPayments,
    fulfillment: verifyFulfillment,
    promotions: verifyPromotions,
    engagement: verifyEngagement,
  }[mode]
  await verify(baseUrl, fixtures)
  console.log(`Verified ${mode} can read its restored synthetic domain records.`)
}

main().catch(error => {
  const message = error instanceof Error ? error.message : 'unknown restored app read failure'
  console.error(`Backup/restore row-read verification failed: ${message}`)
  process.exitCode = 1
})
