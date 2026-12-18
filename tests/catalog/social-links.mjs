import assert from 'node:assert/strict'
import { createHash, randomUUID } from 'node:crypto'
import { readFile, writeFile } from 'node:fs/promises'
import { Pool } from 'pg'
import { chromium } from 'playwright'
import { signInPage } from './mfa.mjs'

const baseURL = 'http://storefront'
const slug = process.env.MODA_TEST_SLUG
assert.ok(slug && /^[a-z0-9-]+$/.test(slug), 'Set MODA_TEST_SLUG to the product fixture from journey.mjs')
const runId = slug + '-social-' + Date.now().toString(36) + '-' + randomUUID().slice(0, 6)
const productFixture = JSON.parse(await readFile('/teststate/product-details-social.json', 'utf8'))
const campaignSlug = productFixture.slug
const campaignVariants = productFixture.variants
const headers = { 'X-Moda-Request': '1' }
const password = 'Local-social-customer-1!'

function checkpoint(stage) {
  console.log(`[social-e2e] ${new Date().toISOString()} ${stage}`)
}
async function withinDeadline(promise, stage, timeout = 15000) {
  let timer
  try {
    return await Promise.race([
      promise,
      new Promise((_, reject) => { timer = setTimeout(() => reject(new Error(`${stage} did not finish within ${timeout}ms`)), timeout) }),
    ])
  } finally {
    clearTimeout(timer)
  }
}
const promotionsDb = new Pool({
  host: 'promotions-db', database: 'promotions', user: 'promotions', password: process.env.PROMOTIONS_TEST_DB_PASSWORD,
})
const catalogDb = new Pool({
  host: 'db', database: 'moda', user: 'moda', password: process.env.CATALOG_TEST_DB_PASSWORD,
})
let checkoutDb
let inventoryDb
let conversionOrderId
let conversionPaymentAttemptId
let disabledOfferState
let capPrefix
let capRowsInserted = false
let capRowsPersistForRestart = false
let syntheticFitVariantIds = []
let fitRowsPersistForRestart = false
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })

async function newPage() {
  const page = await browser.newPage({ baseURL, viewport: { width: 390, height: 844 } })
  page.setDefaultTimeout(15000)
  await page.addInitScript(() => localStorage.setItem('moda.language', 'en'))
  return page
}

async function assertCheckoutResponsiveActions(page, stage, actionNames) {
  for (const width of [320, 768, 1440]) {
    await page.setViewportSize({ width, height: 900 })
    const pageWidth = await page.evaluate(() => ({ viewport: innerWidth, document: document.documentElement.scrollWidth }))
    assert.ok(pageWidth.document <= pageWidth.viewport,
      `${stage} has no horizontal overflow at ${width}px (${JSON.stringify(pageWidth)})`)
    for (const name of actionNames) {
      const action = page.getByRole('button', { name, exact: true })
      await action.waitFor({ state: 'visible' })
      await action.scrollIntoViewIfNeeded()
      assert.equal(await action.isEnabled(), true, `${stage} keeps “${name}” enabled at ${width}px`)
      const bounds = await action.evaluate(element => {
        const rect = element.getBoundingClientRect()
        return { left: rect.left, right: rect.right, top: rect.top, bottom: rect.bottom,
          width: rect.width, viewportWidth: innerWidth, viewportHeight: innerHeight }
      })
      assert.ok(bounds.width > 0 && bounds.left >= 0 && bounds.right <= bounds.viewportWidth &&
        bounds.top < bounds.viewportHeight && bounds.bottom > 0,
      `${stage} keeps “${name}” visible within the ${width}px viewport (${JSON.stringify(bounds)})`)
    }
  }
}

async function gotoDomContentLoaded(page, target, stage) {
  const targetPath = new URL(target, baseURL).pathname
  checkpoint(`${stage} navigation started`)
  try {
    const response = await page.goto(target, { waitUntil: 'domcontentloaded', timeout: 15000 })
    checkpoint(`${stage} DOM content loaded`)
    return response
  } catch (error) {
    throw new Error(`${stage} navigation to ${targetPath} failed before DOMContentLoaded (${error?.name ?? 'Error'})`)
  }
}

async function reloadDomContentLoaded(page, target, stage) {
  const targetUrl = new URL(target, baseURL)
  assert.equal(targetUrl.origin, new URL(baseURL).origin, `${stage} remains on the storefront origin`)
  const targetPath = targetUrl.pathname
  await page.evaluate(path => window.history.replaceState({}, '', path), targetUrl.pathname + targetUrl.search + targetUrl.hash)
  checkpoint(`${stage} full reload started`)
  try {
    const response = await page.reload({ waitUntil: 'domcontentloaded', timeout: 15000 })
    checkpoint(`${stage} DOM content loaded`)
    return response
  } catch (error) {
    throw new Error(`${stage} reload at ${targetPath} failed before DOMContentLoaded (${error?.name ?? 'Error'})`)
  }
}

async function waitForMail(email) {
  const deadline = Date.now() + 15000
  while (Date.now() < deadline) {
    try {
      const timeout = Math.max(1, Math.min(2000, deadline - Date.now()))
      const response = await fetch('http://mailpit:8025/api/v1/message/latest', {
        signal: AbortSignal.timeout(timeout),
      })
      if (response.ok) {
        const message = await response.json()
        if (message.To?.some(recipient => recipient.Address === email) && message.Text?.includes('/verify-email')) return message
      }
    } catch {
      // Mailpit can be briefly unavailable during the Compose restart smoke suite.
    }
    const remaining = deadline - Date.now()
    if (remaining > 0) await new Promise(resolve => setTimeout(resolve, Math.min(300, remaining)))
  }
  assert.fail('No synthetic customer verification email arrived')
}

async function waitForViewResponse(page, stage) {
  const response = await page.waitForResponse(response => new URL(response.url()).pathname === '/api/v1/share-links/views' &&
    response.request().method() === 'POST', { timeout: 15000 })
  checkpoint(`${stage} view response received status=${response.status()}`)
  assert.equal(response.status(), 200)
  let timeoutId
  try {
    const body = await Promise.race([
      response.json(),
      new Promise((_, reject) => { timeoutId = setTimeout(() => reject(new Error(`${stage} view response body did not complete in 15 seconds`)), 15000) }),
    ])
    checkpoint(`${stage} view response body parsed`)
    return body
  } finally {
    clearTimeout(timeoutId)
  }
}

async function waitForProductVariant(page, label, stage) {
  const radio = page.getByRole('radio', { name: label, exact: true })
  try {
    await radio.waitFor({ state: 'visible', timeout: 15000 })
    const checked = await radio.isChecked({ timeout: 15000 })
    assert.equal(checked, true, `${stage} opens the linked ${label} variant`)
  } catch (error) {
    const state = await page.evaluate(() => ({
      path: location.pathname,
      readyState: document.readyState,
      radios: [...document.querySelectorAll('input[type=radio]')].map(input => ({
        label: input.labels?.[0]?.textContent?.trim(),
        value: input.value,
        checked: input.checked,
      })),
      productRequests: performance.getEntriesByType('resource')
        .map(entry => new URL(entry.name).pathname)
        .filter(path => path.startsWith('/api/catalog/products/')),
    })).catch(() => ({ path: 'unavailable' }))
    throw new Error(`${stage} did not show the linked ${label} variant: ${JSON.stringify(state)}`, { cause: error })
  }
}

async function recordInteractionThroughUi(page, kind, action, stage) {
  const path = '/api/v1/share-links/interactions/' + kind
  checkpoint(`${stage} interaction started`)
  const responsePromise = page.waitForResponse(response => {
    try { return new URL(response.url()).pathname === path && response.request().method() === 'POST' }
    catch { return false }
  }, { timeout: 15000 })
  await withinDeadline(action(), `${stage} UI action`)
  checkpoint(`${stage} UI action completed`)
  const response = await withinDeadline(responsePromise, `${stage} response headers`)
  checkpoint(`${stage} response headers received status=${response.status()}`)
  assert.equal(response.status(), 200, `${stage} interaction is accepted`)
  const responseText = await withinDeadline(response.text(), `${stage} response body`)
  let result
  try { result = JSON.parse(responseText) }
  catch { assert.fail(`${stage} interaction returned a non-JSON response (${responseText.length} bytes)`) }
  assert.equal(result.counted, true, `${stage} interaction is counted for the active campaign`)
  checkpoint(`${stage} interaction completed`)
}

async function waitForCreateEnabled(page, stage) {
  try {
    await page.waitForFunction(() => {
      const form = document.querySelector('.social-link-create')
      const button = [...(form?.querySelectorAll('button') ?? [])].find(element => element.textContent?.trim() === 'Create share link')
      return button && !button.disabled
    }, null, { timeout: 15000 })
  } catch (error) {
    const state = await page.evaluate(() => {
      const form = document.querySelector('.social-link-create')
      return {
        path: location.pathname,
        language: localStorage.getItem('moda.language'),
        form: form ? {
          selects: [...form.querySelectorAll('select')].map(select => ({
            label: select.labels?.[0]?.textContent?.trim(),
            disabled: select.disabled,
            value: select.value,
            optionCount: select.options.length,
            options: [...select.options].slice(0, 20).map(option => option.textContent?.trim()),
          })),
          buttons: [...form.querySelectorAll('button')].map(button => ({
            label: button.textContent?.trim(),
            disabled: button.disabled,
          })),
        } : null,
      }
    }).catch(stateError => ({ readError: String(stateError) }))
    throw new Error(`Social create form did not become ready during ${stage}: ${JSON.stringify(state)}`, { cause: error })
  }
}

async function createLink(page, offerId, channel) {
  checkpoint(`waiting for ${channel} form readiness`)
  await waitForCreateEnabled(page, `${channel} link creation`)
  const createForm = page.locator('.social-link-create')
  const offerSelect = createForm.locator('select').nth(0)
  const channelSelect = createForm.locator('select').nth(1)
  await offerSelect.selectOption(offerId)
  assert.equal(await offerSelect.inputValue(), offerId, 'the selected social offer matches its stable offer ID')
  await channelSelect.selectOption(channel)
  const responsePromise = page.waitForResponse(response => response.url().endsWith('/api/v1/seller/share-links') &&
    response.request().method() === 'POST')
  await page.getByRole('button', { name: 'Create share link', exact: true }).click()
  const response = await responsePromise
  assert.equal(response.status(), 201)
  const result = await response.json()
  assert.ok(result.id && result.code && result.shareUrl)
  await page.locator('#created-share-url').waitFor()
  checkpoint(`${channel} link created`)
  assert.equal(await page.locator('#created-share-url').inputValue(), new URL(result.shareUrl, baseURL).href)
  return result
}

try {
  if (process.argv[2] === 'verify-restart') {
    const saved = JSON.parse(await readFile('/teststate/social-links.json', 'utf8'))
    syntheticFitVariantIds = saved.syntheticFitVariantIds ?? []
    capPrefix = saved.capPrefix
    capRowsInserted = Boolean(capPrefix)
    const seller = await newPage()
    checkpoint('seller sign-in started')
    await signInPage(seller, 'deniz', process.env.MODA_DENIZ_PASSWORD || 'deniz-local')
    checkpoint('seller sign-in completed')
    let cursor = null
    let link
    let pagesVisited = 0
    for (let pageIndex = 0; pageIndex < 20 && !link; pageIndex++) {
      const path = '/api/v1/seller/share-links' + (cursor ? '?cursor=' + encodeURIComponent(cursor) : '')
      const response = await seller.request.get(path, { headers })
      assert.equal(response.status(), 200)
      const report = await response.json()
      pagesVisited++
      link = report.items.find(item => item.id === saved.linkId)
      if (link || !report.hasMore) break
      assert.ok(report.nextCursor, 'restart verification can continue to an older seller report page')
      cursor = report.nextCursor
    }
    assert.ok(link, 'the Promotions link survives a service restart')
    if (saved.capPrefix) {
      const verifyCapCount = await promotionsDb.query('SELECT count(*)::int AS count FROM share_links WHERE seller_id=$1 AND product_slug LIKE $2',
        ['deniz', saved.capPrefix + '-%'])
      assert.equal(verifyCapCount.rows[0]?.count, 501, 'the 501 synthetic cursor rows are still present after Promotions restart')
      assert.ok(pagesVisited > 1,
        `restart verification traverses older cursor pages before finding the saved campaign (pages=${pagesVisited})`)
      assert.equal(pagesVisited, saved.campaignPage,
        'restart verification finds the campaign on the same bounded cursor page as before restart')
    }
    assert.equal(link.productPageLoads, saved.productPageLoads)
    assert.equal(link.code, null, 'the raw campaign code is never recoverable from the report')
    assert.equal(link.successfulCartAdds, saved.successfulCartAdds)
    assert.equal(link.quotesCreated, saved.quotesCreated)
    assert.equal(link.paymentAttemptsStarted, saved.paymentAttemptsStarted)
    assert.equal(link.paymentAttemptsFailed, saved.paymentAttemptsFailed)
    assert.equal(link.paymentAttemptsCaptured, saved.paymentAttemptsCaptured)
    assert.equal(link.confirmedOrders, saved.confirmedOrders)
    assert.deepEqual(link.purchasedBoutiques, saved.purchasedBoutiques,
      'source and purchased-boutique aggregates survive a Promotions restart')
    assert.equal(link.categoryId, saved.categoryId)
    assert.equal(link.categoryName, saved.categoryName)
    assert.deepEqual(link.fitVariants, saved.fitVariants, 'aggregate fit counts survive a Promotions service restart')
    assert.equal(link.fitVariantsHasMore, saved.fitVariantsHasMore)
    assert.equal(link.fitVariantsOmitted, saved.fitVariantsOmitted)
    const stored = await promotionsDb.query('SELECT encode(campaign_code_hash, \'hex\') AS digest FROM share_links WHERE id=$1', [saved.linkId])
    assert.equal(stored.rows[0]?.digest, saved.codeDigest)
    const fitColumns = await promotionsDb.query(`
      SELECT column_name FROM information_schema.columns
      WHERE table_schema='public' AND table_name='campaign_fit_aggregates'
    `)
    assert.ok(fitColumns.rows.length > 0, 'the aggregate fit table exists after restart')
    assert.equal(fitColumns.rows.some(({ column_name }) => /customer|visitor|session|cart|order|ip|device|interaction|code/i.test(column_name)), false,
      'fit aggregates persist without person, visit, commerce, device or raw-code identifiers')
    if (saved.syntheticFitVariantIds?.length) {
      await promotionsDb.query('DELETE FROM campaign_fit_aggregates WHERE campaign_id=$1 AND selected_variant_id=ANY($2::uuid[])',
        [saved.linkId, saved.syntheticFitVariantIds])
      syntheticFitVariantIds = []
    }
    if (saved.capPrefix) {
      const capCount = await promotionsDb.query('SELECT count(*)::int AS count FROM share_links WHERE seller_id=$1 AND product_slug LIKE $2',
        ['deniz', saved.capPrefix + '-%'])
      assert.equal(capCount.rows[0]?.count, 501, 'the bounded cursor fixture remains persisted through the Promotions restart')
      await promotionsDb.query('DELETE FROM share_links WHERE seller_id=$1 AND product_slug LIKE $2',
        ['deniz', saved.capPrefix + '-%'])
      capRowsInserted = false
    }
    await seller.close()
    console.log('Verified Promotions seller report and aggregate counts survive service restart:', saved.linkId)
    process.exitCode = 0
  } else {
    const seller = await newPage()
    checkpoint('primary seller sign-in started')
    await signInPage(seller, 'deniz', process.env.MODA_DENIZ_PASSWORD || 'deniz-local')
    checkpoint('primary seller sign-in completed')
    await seller.goto('/seller')
    await seller.getByRole('button', { name: 'Social links', exact: true }).click()
    await seller.getByRole('heading', { name: 'Social links', exact: true }).waitFor()
    checkpoint('seller social-links view opened')
    const product = await (await seller.request.get('/api/catalog/products/' + campaignSlug + '?lang=en', { headers })).json()
    const initialCategory = await catalogDb.query('SELECT category_id FROM products WHERE id=$1', [productFixture.productId])
    assert.ok(initialCategory.rows[0]?.category_id)
    const variant = product.variants.find(item => item.id === campaignVariants.M.variantId)
    assert.ok(variant, 'the synthetic product has a stable M variant')
    const denizOffer = variant.offers.find(offer => offer.sellerId === 'deniz')
    const kiyiOffer = variant.offers.find(offer => offer.sellerId === 'kiyi')
    assert.equal(denizOffer?.id, campaignVariants.M.denizOfferId)
    assert.equal(kiyiOffer?.id, campaignVariants.M.kiyiOfferId)
    assert.ok(denizOffer && kiyiOffer, 'the social journey has seller-owned offers from two boutiques')

    const createForm = seller.locator('.social-link-create')
    const offerSelect = createForm.locator('select').nth(0)
    const channelSelect = createForm.locator('select').nth(1)
    const offerOption = offerSelect.locator(`option[value="${denizOffer.id}"]`)
    await offerOption.waitFor({ state: 'attached', timeout: 15000 })
    await offerSelect.selectOption(denizOffer.id)
    assert.equal(await offerSelect.inputValue(), denizOffer.id, 'seller link form selects its active offer by stable offer ID')
    checkpoint('seller offer loaded and selected')
    assert.equal(await createForm.getByLabel('Active offer').count(), 1, 'the active offer control is associated with its visible label')
    assert.equal(await createForm.getByLabel('Channel').count(), 1, 'the channel control is associated with its visible label')
    await seller.setViewportSize({ width: 320, height: 844 })
    await seller.locator('.social-link-create').waitFor()
    assert.equal(await seller.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true,
      'seller social link flow has no horizontal overflow at 320px')
    await offerSelect.focus()
    await seller.keyboard.press('Tab')
    assert.equal(await channelSelect.evaluate(element => element === document.activeElement), true,
      'channel selection follows the offer in keyboard order')
    await seller.keyboard.press('Tab')
    assert.equal(await seller.getByRole('button', { name: 'Create share link', exact: true }).evaluate(element => element === document.activeElement), true,
      'the primary create action is keyboard reachable')
    checkpoint('keyboard and responsive form checks completed')
    await seller.setViewportSize({ width: 768, height: 900 })
    assert.equal(await seller.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true,
      'seller social link flow has no horizontal overflow at 768px')
    await seller.setViewportSize({ width: 1440, height: 900 })
    assert.equal(await seller.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true,
      'seller social link flow has no horizontal overflow at 1440px')
    await seller.getByRole('button', { name: 'Türkçe', exact: true }).click()
    await seller.getByRole('heading', { name: 'Sosyal bağlantılar', exact: true }).waitFor()
    await seller.getByRole('button', { name: 'English', exact: true }).click()
    await waitForCreateEnabled(seller, 'after switching back to English')
    checkpoint('English social form is ready')

    const instagram = await createLink(seller, denizOffer.id, 'instagram')
    const tiktok = await createLink(seller, denizOffer.id, 'tiktok')
    checkpoint('both channels created; checking report language')

    const admin = await newPage()
    await signInPage(admin, 'admin', process.env.MODA_ADMIN_PASSWORD || 'admin-local')
    const categoryEdit = await admin.request.put('/api/v1/admin/products/' + productFixture.productId, {
      headers,
      data: { translations: productFixture.translations, reason: 'Verify that active campaign category labels remain snapshotted' },
    })
    assert.equal(categoryEdit.status(), 204, 'the Catalog Admin can update localized category presentation')
    const updatedCategory = await catalogDb.query('SELECT category_id FROM products WHERE id=$1', [productFixture.productId])
    assert.ok(updatedCategory.rows[0]?.category_id)
    assert.notEqual(updatedCategory.rows[0].category_id, initialCategory.rows[0].category_id,
      'Catalog changes the stable product category ID with the published Turkish category reclassification')
    await admin.close()

    const createdReport = await (await seller.request.get('/api/v1/seller/share-links', { headers })).json()
    const categorySnapshot = createdReport.items.find(item => item.id === instagram.id)
    assert.ok(categorySnapshot.categoryId, 'campaigns snapshot the stable Catalog category ID')
    assert.equal(categorySnapshot.categoryId, initialCategory.rows[0].category_id,
      'the campaign keeps the stable source category identity captured at link creation')
    assert.equal(categorySnapshot.categoryName, 'Pantolon', 'campaigns snapshot the Turkish category label at creation')

    for (const width of [320, 768, 1440]) {
      await seller.setViewportSize({ width, height: 900 })
      assert.equal(await seller.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true,
        `created social reports have no horizontal overflow at ${width}px`)
    }
    await seller.getByText('Purchased boutiques', { exact: true }).first().waitFor()
    await seller.getByText('Counts are Checkout seller-order aggregates, not shipment or delivery status.', { exact: true }).first().waitFor()
    await seller.getByRole('button', { name: 'Türkçe', exact: true }).click()
    await seller.getByText('Satın alınan butikler', { exact: true }).first().waitFor()
    await seller.getByText('Sayılar Checkout içindeki satıcı siparişi kayıtlarının toplamıdır; gönderim veya teslimat durumunu göstermez.', { exact: true }).first().waitFor()
    await seller.getByRole('button', { name: 'English', exact: true }).click()
    checkpoint('bilingual report labels verified')
    const instagramCode = new URL(instagram.shareUrl, baseURL).hash.slice('#campaign='.length)
    const tiktokCode = new URL(tiktok.shareUrl, baseURL).hash.slice('#campaign='.length)
    assert.match(instagramCode, /^[A-Za-z0-9_-]{43}$/)
    assert.match(tiktokCode, /^[A-Za-z0-9_-]{43}$/)
    assert.notEqual(instagramCode, tiktokCode, 'Instagram and TikTok get distinct opaque codes')
    assert.equal(new URL(instagram.shareUrl, baseURL).searchParams.get('variant'), variant.id)
    assert.equal(new URL(instagram.shareUrl, baseURL).searchParams.has('campaign'), false,
      'campaign code is a URL fragment and is not sent in the page request or server logs')

    const sellerReportResponse = await seller.request.get('/api/v1/seller/share-links', { headers })
    assert.equal(sellerReportResponse.status(), 200)
    const sellerReport = await sellerReportResponse.json()
    const listedInstagram = sellerReport.items.find(item => item.id === instagram.id)
    assert.ok(listedInstagram)
    assert.equal(listedInstagram.code, null, 'raw codes are returned only in the create response')
    assert.equal(listedInstagram.shareUrl, null)
    const reportText = JSON.stringify(sellerReport)
    assert.equal(reportText.includes('@example.test'), false, 'seller reports contain no customer PII')
    const persistedHash = await promotionsDb.query('SELECT encode(campaign_code_hash, \'hex\') AS digest FROM share_links WHERE id=$1', [instagram.id])
    const codeDigest = createHash('sha256').update(instagramCode, 'utf8').digest('hex')
    assert.equal(persistedHash.rows[0]?.digest, codeDigest, 'Promotions stores only the SHA-256 code digest')
    const productSnapshot = await promotionsDb.query('SELECT product_id FROM share_links WHERE id=$1', [instagram.id])
    assert.equal(productSnapshot.rows[0]?.product_id, productFixture.productId,
      'a share link keeps the stable Catalog product identity for other sizes')
    assert.equal(JSON.stringify((await promotionsDb.query('SELECT to_jsonb(l) AS row FROM share_links l WHERE id=$1', [instagram.id])).rows[0]).includes(instagramCode), false)

    const anonymous = await newPage()
    const sharePagePath = instagram.shareUrl
    let pageViewPosts = 0
    const viewRequests = []
    const viewResponses = []
    const viewVariantIds = []
    let viewFailures = 0
    let viewRequestsFinished = 0
    let consoleErrorCount = 0
    const pageErrorNames = []
    const isViewPath = value => {
      try { return new URL(value).pathname === '/api/v1/share-links/views' } catch { return false }
    }
    anonymous.on('request', request => {
      if (!isViewPath(request.url()) || request.method() !== 'POST') return
      pageViewPosts++
      viewVariantIds.push(request.postDataJSON()?.variantId ?? null)
      viewRequests.push({ path: '/api/v1/share-links/views', method: 'POST' })
      checkpoint('anonymous campaign view request observed')
    })
    anonymous.on('response', response => {
      if (!isViewPath(response.url()) || response.request().method() !== 'POST') return
      viewResponses.push({ path: '/api/v1/share-links/views', status: response.status() })
      checkpoint(`anonymous campaign view HTTP response observed status=${response.status()}`)
    })
    anonymous.on('requestfailed', request => {
      if (isViewPath(request.url()) && request.method() === 'POST') viewFailures++
    })
    anonymous.on('requestfinished', request => {
      if (!isViewPath(request.url()) || request.method() !== 'POST') return
      viewRequestsFinished++
      checkpoint('anonymous campaign view request finished')
    })
    anonymous.on('console', message => { if (message.type() === 'error') consoleErrorCount++ })
    anonymous.on('pageerror', error => { pageErrorNames.push(error.name) })
    const initialView = waitForViewResponse(anonymous, 'Instagram active link')
    checkpoint('anonymous campaign product opened')
    const productResponse = await gotoDomContentLoaded(anonymous, sharePagePath, 'Instagram product')
    assert.equal(productResponse?.headers()['referrer-policy'], 'no-referrer', 'the storefront forbids sending share URL referrers to external origins')
    checkpoint('Instagram product referrer policy verified')
    await waitForProductVariant(anonymous, 'M', 'Anonymous Instagram product')
    checkpoint('Instagram linked variant is visible and selected')
    let initialViewResult
    try {
      initialViewResult = await initialView
    } catch (error) {
      const pageState = await anonymous.evaluate(() => ({
        path: location.pathname,
        variantQueryPresent: new URLSearchParams(location.search).has('variant'),
        campaignFragmentPresent: location.hash.startsWith('#campaign='),
        readyState: document.readyState,
        radioCount: document.querySelectorAll('input[type=radio]').length,
      })).catch(() => ({ path: 'unavailable', variantQueryPresent: false, campaignFragmentPresent: false }))
      throw new Error(`Instagram active-link view did not complete: ${JSON.stringify({
        page: pageState, pageViewPosts, requests: viewRequests, responses: viewResponses, viewFailures, viewRequestsFinished,
        consoleErrorCount, pageErrorNames, waitErrorName: error?.name ?? 'Error',
      })}`, { cause: error })
    }
    assert.equal(initialViewResult.counted, true, 'an active exact-target share link records a raw page-load event')
    checkpoint('anonymous product load counted')
    assert.equal(pageViewPosts, 1, 'React StrictMode effect replay sends only one view event for this page load')
    assert.deepEqual(viewVariantIds, [variant.id], 'page-load attribution stays tied to the immutable linked variant')

    const missingSlug = 'missing-' + runId
    const missingPage = await newPage()
    let missingPageViewPosts = 0
    missingPage.on('request', request => {
      if (isViewPath(request.url()) && request.method() === 'POST') missingPageViewPosts++
    })
    const missingCatalogResponse = missingPage.waitForResponse(response => {
      try { return new URL(response.url()).pathname === '/api/catalog/products/' + missingSlug }
      catch { return false }
    }, { timeout: 15000 })
    const pageLoadsBeforeMissing = await promotionsDb.query(
      'SELECT product_page_loads FROM share_links WHERE id=$1', [instagram.id])
    const missingProductPath = `/products/${missingSlug}?variant=${variant.id}#campaign=${instagramCode}`
    await gotoDomContentLoaded(missingPage, missingProductPath, 'Missing campaign product')
    assert.equal((await missingCatalogResponse).status(), 404, 'the synthetic missing product route returns 404')
    await missingPage.getByText('Product not found.', { exact: true }).waitFor()
    await missingPage.waitForTimeout(200)
    assert.equal(missingPageViewPosts, 0, 'a 404 product does not submit a campaign page-load event')
    const pageLoadsAfterMissing = await promotionsDb.query(
      'SELECT product_page_loads FROM share_links WHERE id=$1', [instagram.id])
    assert.equal(pageLoadsAfterMissing.rows[0]?.product_page_loads, pageLoadsBeforeMissing.rows[0]?.product_page_loads,
      'a 404 product leaves the campaign page-load aggregate unchanged')
    await missingPage.close()

    const alternateVariant = product.variants.find(item => item.id !== variant.id)
    assert.ok(alternateVariant, 'the measurement fixture has another active size')
    for (const width of [320, 768, 1440]) {
      await anonymous.setViewportSize({ width, height: 900 })
      assert.equal(await anonymous.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true,
        `campaign product content fits at ${width}px before opening the size guide`)
      await recordInteractionThroughUi(anonymous, 'size-selection', () =>
        anonymous.getByRole('radio', { name: alternateVariant.label, exact: true }).click(), `selecting S at ${width}px`)
      const smallGuide = anonymous.getByRole('button', { name: 'Show size guide', exact: true })
      await recordInteractionThroughUi(anonymous, 'measurement-guide-open', async () => {
        await smallGuide.focus()
        await anonymous.keyboard.press('Enter')
      }, `opening the S measurement guide by keyboard at ${width}px`)
      assert.equal(await anonymous.getByRole('button', { name: 'Hide size guide', exact: true }).getAttribute('aria-expanded'), 'true')
      assert.equal(await anonymous.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true,
        `opened S size guide fits at ${width}px`)
      await recordInteractionThroughUi(anonymous, 'size-selection', () =>
        anonymous.getByRole('radio', { name: 'M', exact: true }).click(), `returning to M at ${width}px`)
      const mediumGuide = anonymous.getByRole('button', { name: 'Show size guide', exact: true })
      await recordInteractionThroughUi(anonymous, 'measurement-guide-open', () => mediumGuide.click(), `opening the M measurement guide at ${width}px`)
      assert.equal(await anonymous.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true,
        `opened M size guide fits at ${width}px`)
    }
    assert.equal(pageViewPosts, 1, 'selecting sizes within one product-page load does not add more raw page-load events')
    await recordInteractionThroughUi(anonymous, 'size-selection', () =>
      anonymous.getByRole('radio', { name: alternateVariant.label, exact: true }).click(), 'changing size before a full-page reload')
    assert.equal(new URL(anonymous.url()).searchParams.get('variant'), alternateVariant.id,
      'the selected size is reflected in the product URL')
    assert.equal(new URL(anonymous.url()).searchParams.get('campaignVariant'), variant.id,
      'the campaign target remains separate from the selected size')
    const selectedSizeReturnPath = anonymous.url().replace(baseURL, '')
    const resizedPageView = waitForViewResponse(anonymous, 'resized campaign link reload')
    await reloadDomContentLoaded(anonymous, selectedSizeReturnPath, 'Resized campaign product reload')
    await waitForProductVariant(anonymous, alternateVariant.label, 'Resized campaign product reload')
    assert.equal((await resizedPageView).counted, true,
      'a reload records a new raw page-load event for the original link target')
    assert.equal(pageViewPosts, 2, 'a full product-page reload is a new raw page load')
    assert.equal(viewVariantIds[1], variant.id, 'a reload after selecting another size still counts the original linked variant')
    checkpoint('changed-size campaign survives reload with immutable link target')
    await anonymous.getByRole('link', { name: 'Create a customer account', exact: true }).first().click()
    assert.equal(new URL(anonymous.url()).pathname, '/register')
    const accountEmail = `social-${runId}@example.test`
    await anonymous.getByLabel('Display name').fill('Synthetic Social Shopper')
    await anonymous.getByLabel('Email', { exact: true }).fill(accountEmail)
    await anonymous.getByLabel('New password').fill(password)
    await anonymous.getByRole('button', { name: 'Create account', exact: true }).click()
    await anonymous.getByText('Check your email to verify your account.').waitFor()
    checkpoint('customer registration submitted')
    const email = await waitForMail(accountEmail)
    const verifyUrl = new URL(email.Text.match(/https?:\/\/[^\s<>]+/)?.[0])
    assert.equal(verifyUrl.pathname, '/verify-email')
    assert.equal(new URLSearchParams(verifyUrl.hash.slice(1)).get('returnTo'), selectedSizeReturnPath,
      'the verification email carries only a fragment return target, including the selected size and immutable campaign target')
    await gotoDomContentLoaded(anonymous, verifyUrl.pathname + verifyUrl.search + verifyUrl.hash, 'Email verification')
    await anonymous.getByRole('button', { name: 'Verify email', exact: true }).click()
    await anonymous.getByText('Email verified. You can now sign in.').waitFor()
    checkpoint('customer email verified')
    await anonymous.getByRole('link', { name: 'Back to sign in', exact: true }).click()
    const authReturnView = waitForViewResponse(anonymous)
    await anonymous.getByLabel('Account', { exact: true }).fill(accountEmail)
    await anonymous.getByLabel('Password', { exact: true }).fill(password)
    checkpoint('customer sign-in submitted')
    await anonymous.getByRole('button', { name: 'Sign in', exact: true }).click()
    try {
      await anonymous.waitForURL(url => url.pathname === '/products/' + campaignSlug &&
        url.searchParams.get('variant') === alternateVariant.id && url.searchParams.get('campaignVariant') === variant.id &&
        url.hash === '#campaign=' + instagramCode, { timeout: 15000 })
    } catch (error) {
      const routeState = await anonymous.evaluate(() => ({
        pathname: location.pathname,
        selectedVariantPresent: new URLSearchParams(location.search).has('variant'),
        campaignVariantPresent: new URLSearchParams(location.search).has('campaignVariant'),
        campaignFragmentPresent: location.hash.startsWith('#campaign='),
      })).catch(() => ({ unavailable: true }))
      throw new Error(`Customer sign-in did not return to the campaign product: ${JSON.stringify(routeState)}`, { cause: error })
    }
    checkpoint('customer returned to campaign product')
    await anonymous.getByRole('button', { name: 'Add to cart', exact: true }).first().waitFor()
    assert.equal((await authReturnView).counted, true, 'the return to the share link records a normal page load')
    assert.equal(viewVariantIds[2], variant.id, 'the post-sign-in page view remains attributed to the original variant')
    assert.equal(await anonymous.getByRole('radio', { name: alternateVariant.label, exact: true }).isChecked(), true,
      'sign-in returns to the selected size')
    const alternateKiyiOffer = alternateVariant.offers.find(offer => offer.sellerId === 'kiyi')
    assert.ok(alternateKiyiOffer, 'the selected size has a Kiyi offer for the attribution add journey')
    // Follow the same campaign to a separate boutique listing.
    const kiyiListing = new URL(anonymous.url())
    kiyiListing.searchParams.set('seller', 'kiyi')
    await anonymous.goto(kiyiListing.href, { waitUntil: 'domcontentloaded' })
    const sellerRow = anonymous.locator('.product-offer').filter({ hasText: 'Kıyı Studio' })
    await sellerRow.getByRole('button', { name: 'Add to cart', exact: true }).click()
    await sellerRow.getByText('Added to cart.', { exact: true }).waitFor()
    checkpoint('first-touch cart add completed')

    const secondCampaignPage = waitForViewResponse(anonymous, 'TikTok active link')
    await gotoDomContentLoaded(anonymous, tiktok.shareUrl, 'TikTok product')
    await waitForProductVariant(anonymous, 'M', 'TikTok product')
    assert.equal((await secondCampaignPage).counted, true)
    const secondAdd = await anonymous.request.put('/api/v1/cart/items/' + kiyiOffer.id, {
      headers, data: { quantity: 2, campaignCode: tiktokCode },
    })
    assert.equal(secondAdd.status(), 200)
    const cart = await (await anonymous.request.get('/api/v1/cart?lang=en', { headers })).json()
    assert.equal(Object.hasOwn(cart, 'campaignId'), false, 'customer cart contract omits internal campaign IDs')
    checkoutDb = new Pool({
      host: 'checkout-db', database: 'checkout', user: 'checkout', password: process.env.CHECKOUT_TEST_DB_PASSWORD,
    })
    const cartRow = await checkoutDb.query('SELECT campaign_id,campaign_capture_closed FROM carts WHERE id=$1', [cart.id])
    assert.equal(cartRow.rows[0]?.campaign_id, instagram.id, 'the first valid campaign is retained after a later link is opened and added')
    assert.equal(cartRow.rows[0]?.campaign_capture_closed, true)
    const removeMedium = await anonymous.request.delete('/api/v1/cart/items/' + kiyiOffer.id, { headers })
    assert.equal(removeMedium.status(), 200)
    assert.equal((await removeMedium.json()).lines.length, 1)
    const emptied = await anonymous.request.delete('/api/v1/cart/items/' + alternateKiyiOffer.id, { headers })
    assert.equal(emptied.status(), 200)
    assert.equal((await emptied.json()).lines.length, 0)
    const resetCart = await checkoutDb.query('SELECT campaign_id,campaign_capture_closed FROM carts WHERE id=$1', [cart.id])
    assert.equal(resetCart.rows[0]?.campaign_id, null, 'removing the last offer starts a new empty-basket attribution window')
    assert.equal(resetCart.rows[0]?.campaign_capture_closed, false)
    const nextBasketAdd = await anonymous.request.put('/api/v1/cart/items/' + kiyiOffer.id, {
      headers, data: { quantity: 1, campaignCode: tiktokCode },
    })
    assert.equal(nextBasketAdd.status(), 200)
    const recapturedCart = await checkoutDb.query('SELECT campaign_id,campaign_capture_closed FROM carts WHERE id=$1', [cart.id])
    assert.equal(recapturedCart.rows[0]?.campaign_id, tiktok.id, 'the next basket can capture a new first valid campaign')
    assert.equal(recapturedCart.rows[0]?.campaign_capture_closed, true)
    checkpoint('empty basket reset and second campaign captured')
    await checkoutDb.end()
    checkoutDb = undefined

    inventoryDb = new Pool({
      host: 'inventory-db', database: 'inventory', user: 'inventory', password: process.env.INVENTORY_TEST_DB_PASSWORD,
    })

    const wrongTarget = await seller.request.post('/api/v1/share-links/views', {
      headers, data: { code: instagramCode, slug: campaignSlug + '-wrong', variantId: variant.id },
    })
    assert.equal((await wrongTarget.json()).counted, false)
    const invalidLinkView = await seller.request.post('/api/v1/share-links/views', {
      headers, data: { code: 'X'.repeat(43), slug: campaignSlug, variantId: variant.id },
    })
    assert.equal((await invalidLinkView.json()).counted, false)
    const otherProductResponse = await seller.request.get('/api/catalog/products/canvas-tote?lang=en', { headers })
    assert.equal(otherProductResponse.status(), 200)
    const otherProduct = await otherProductResponse.json()
    const otherProductVariantId = otherProduct.variants[0]?.id
    assert.ok(otherProductVariantId)
    const wrongSelectedVariant = await seller.request.post('/api/v1/share-links/interactions/size-selection', {
      headers, data: { code: instagramCode, slug: campaignSlug, linkVariantId: variant.id, selectedVariantId: otherProductVariantId },
    })
    assert.equal((await wrongSelectedVariant.json()).counted, false,
      'a campaign cannot count a selected variant from another product')
    const wrongLinkedVariant = await seller.request.post('/api/v1/share-links/interactions/size-selection', {
      headers, data: { code: instagramCode, slug: campaignSlug, linkVariantId: otherProductVariantId, selectedVariantId: variant.id },
    })
    assert.equal((await wrongLinkedVariant.json()).counted, false, 'a campaign code is bound to its original linked variant')
    const invalidInteraction = await seller.request.post('/api/v1/share-links/interactions/measurement-guide-open', {
      headers, data: { code: 'X'.repeat(43), slug: campaignSlug, linkVariantId: variant.id, selectedVariantId: variant.id },
    })
    assert.equal((await invalidInteraction.json()).counted, false, 'an invalid campaign code cannot count fit interactions')
    const nullSlugInteraction = await seller.request.post('/api/v1/share-links/interactions/size-selection', {
      headers, data: { code: instagramCode, slug: null, linkVariantId: variant.id, selectedVariantId: variant.id },
    })
    assert.equal((await nullSlugInteraction.json()).counted, false, 'a null product slug is rejected without an error')
    const missingSlugInteraction = await seller.request.post('/api/v1/share-links/interactions/size-selection', {
      headers, data: { code: instagramCode, linkVariantId: variant.id, selectedVariantId: variant.id },
    })
    assert.equal((await missingSlugInteraction.json()).counted, false, 'a missing product slug is rejected without an error')

    const directRegistration = await seller.request.post('/api/v1/auth/customers/register', {
      headers, data: { email: `unsafe-${runId}@example.test`, password, displayName: 'Unsafe Return', returnTo: 'https://attacker.example/' },
    })
    assert.equal(directRegistration.status(), 400, 'Identity rejects an external return URL')
    const escapedReturn = await seller.request.post('/api/v1/auth/customers/register', {
      headers, data: { email: `escaped-${runId}@example.test`, password, displayName: 'Unsafe Return', returnTo: '//attacker.example/' },
    })
    assert.equal(escapedReturn.status(), 400, 'Identity rejects protocol-relative return paths')

    const sourceOfferState = await inventoryDb.query('SELECT is_active FROM offers WHERE id=$1', [denizOffer.id])
    assert.equal(sourceOfferState.rowCount, 1, 'the social source offer exists before the inactive-offer check')
    disabledOfferState = { id: denizOffer.id, isActive: sourceOfferState.rows[0].is_active }
    await inventoryDb.query('UPDATE offers SET is_active=false WHERE id=$1', [denizOffer.id])
    const removeBeforeInactiveSourceAdd = await anonymous.request.delete('/api/v1/cart/items/' + kiyiOffer.id, { headers })
    assert.equal(removeBeforeInactiveSourceAdd.status(), 200)
    assert.equal((await removeBeforeInactiveSourceAdd.json()).lines.length, 0)
    checkoutDb = new Pool({
      host: 'checkout-db', database: 'checkout', user: 'checkout', password: process.env.CHECKOUT_TEST_DB_PASSWORD,
    })
    const emptyBeforeInactiveSourceAdd = await checkoutDb.query(
      'SELECT campaign_id,campaign_capture_closed FROM carts WHERE id=$1', [cart.id])
    assert.equal(emptyBeforeInactiveSourceAdd.rows[0]?.campaign_id, null)
    const inactiveSourceCartAdd = await anonymous.request.put('/api/v1/cart/items/' + kiyiOffer.id, {
      headers, data: { quantity: 1, campaignCode: tiktokCode },
    })
    assert.equal(inactiveSourceCartAdd.status(), 200,
      'a valid customer offer can still be added while the campaign source offer is inactive')
    const afterInactiveSourceAdd = await checkoutDb.query(
      'SELECT campaign_id,campaign_capture_closed FROM carts WHERE id=$1', [cart.id])
    assert.equal(afterInactiveSourceAdd.rows[0]?.campaign_id, null,
      'an inactive source offer cannot capture a campaign on a different active boutique offer')
    assert.equal(afterInactiveSourceAdd.rows[0]?.campaign_capture_closed, true,
      'the first successful cart addition closes first-touch capture even when its inactive-source code is rejected')
    await checkoutDb.end()
    checkoutDb = undefined
    const inactiveView = await seller.request.post('/api/v1/share-links/views', {
      headers, data: { code: tiktokCode, slug: campaignSlug, variantId: variant.id },
    })
    assert.equal((await inactiveView.json()).counted, false, 'an inactive source offer cannot add page-load events')
    const inactiveInteraction = await seller.request.post('/api/v1/share-links/interactions/size-selection', {
      headers, data: { code: tiktokCode, slug: campaignSlug, linkVariantId: variant.id, selectedVariantId: variant.id },
    })
    assert.equal((await inactiveInteraction.json()).counted, false, 'an inactive source offer cannot add fit interactions')
    const inactiveProductView = waitForViewResponse(anonymous, 'Inactive-offer TikTok link')
    await reloadDomContentLoaded(anonymous, tiktok.shareUrl, 'Inactive-offer TikTok product')
    await waitForProductVariant(anonymous, 'M', 'Inactive-offer TikTok product')
    assert.equal((await inactiveProductView).counted, false,
      'the product and size remain viewable while an inactive offer contributes no campaign page load')

    const revoke = await seller.request.post('/api/v1/seller/share-links/' + tiktok.id + '/revoke', { headers, data: {} })
    assert.equal(revoke.status(), 204)
    const revokedView = await seller.request.post('/api/v1/share-links/views', {
      headers, data: { code: tiktokCode, slug: campaignSlug, variantId: variant.id },
    })
    assert.equal((await revokedView.json()).counted, false, 'a revoked code cannot add page-load events')
    const revokedInteraction = await seller.request.post('/api/v1/share-links/interactions/measurement-guide-open', {
      headers, data: { code: tiktokCode, slug: campaignSlug, linkVariantId: variant.id, selectedVariantId: variant.id },
    })
    assert.equal((await revokedInteraction.json()).counted, false, 'a revoked campaign cannot add fit interactions')
    const revokedProductView = waitForViewResponse(anonymous, 'Revoked TikTok link')
    await reloadDomContentLoaded(anonymous, tiktok.shareUrl, 'Revoked TikTok product')
    await waitForProductVariant(anonymous, 'M', 'Revoked TikTok product')
    assert.equal((await revokedProductView).counted, false, 'a revoked campaign link still opens its product and variant without counting a load')
    const invalidCode = 'X'.repeat(43)
    const invalidProductView = waitForViewResponse(anonymous, 'Invalid campaign link')
    await reloadDomContentLoaded(anonymous, `/products/${campaignSlug}?variant=${variant.id}#campaign=${invalidCode}`, 'Invalid-link product')
    await waitForProductVariant(anonymous, 'M', 'Invalid-link product')
    assert.equal((await invalidProductView).counted, false, 'an invalid campaign code does not block the product or count a load')

    const cartBeforeConversion = await (await anonymous.request.get('/api/v1/cart?lang=en', { headers })).json()
    assert.equal(cartBeforeConversion.lines.length, 1, 'the inactive-source check leaves one synthetic Kiyi line to clear')
    const clearCart = await anonymous.request.delete('/api/v1/cart/items/' + kiyiOffer.id, { headers })
    assert.equal(clearCart.status(), 200)
    assert.equal((await clearCart.json()).lines.length, 0, 'the conversion journey starts with an empty cart')

    const restoreSource = await inventoryDb.query('UPDATE offers SET is_active=$1 WHERE id=$2 RETURNING is_active',
      [disabledOfferState.isActive, denizOffer.id])
    assert.equal(restoreSource.rowCount, 1)
    assert.equal(restoreSource.rows[0].is_active, true, 'the campaign source offer is active for the synthetic conversion')
    disabledOfferState = null

    const stockDeadline = Date.now() + 20000
    let availableKiyi
    while (Date.now() < stockDeadline) {
      const stock = await inventoryDb.query('SELECT stock,reserved,is_active FROM offers WHERE id=$1', [kiyiOffer.id])
      availableKiyi = stock.rows[0]
      if (availableKiyi?.is_active && availableKiyi.stock > availableKiyi.reserved) break
      await new Promise(resolve => setTimeout(resolve, 250))
    }
    assert.ok(availableKiyi?.is_active && availableKiyi.stock > availableKiyi.reserved,
      'the synthetic Kiyi M offer has one sellable unit before checkout')

    const beforeConversionResponse = await seller.request.get('/api/v1/seller/share-links', { headers })
    assert.equal(beforeConversionResponse.status(), 200)
    const beforeConversion = (await beforeConversionResponse.json()).items.find(item => item.id === instagram.id)
    assert.ok(beforeConversion)
    assert.equal(beforeConversion.confirmedOrders, 0, 'a campaign has no paid conversion before checkout capture')

    const conversionView = waitForViewResponse(anonymous, 'Instagram conversion link')
    const conversionPath = new URL(instagram.shareUrl, baseURL)
    conversionPath.searchParams.set('seller', 'kiyi')
    await reloadDomContentLoaded(anonymous, conversionPath.pathname + conversionPath.search + conversionPath.hash, 'Instagram conversion product')
    await waitForProductVariant(anonymous, 'M', 'Instagram conversion product')
    assert.equal((await conversionView).counted, true, 'the conversion shopper opens the active synthetic share link')
    const conversionSellerRow = anonymous.locator('.product-offer').filter({ hasText: 'Kıyı Studio' })
    const conversionAdd = anonymous.waitForResponse(response =>
      new URL(response.url()).pathname === '/api/v1/cart/items/' + kiyiOffer.id && response.request().method() === 'PUT',
    { timeout: 15000 })
    await conversionSellerRow.getByRole('button', { name: 'Add to cart', exact: true }).click()
    assert.equal((await conversionAdd).status(), 200, 'the shopper adds the purchased boutique offer through the product UI')
    await conversionSellerRow.getByText('Added to cart.', { exact: true }).waitFor()

    const conversionCart = await (await anonymous.request.get('/api/v1/cart?lang=en', { headers })).json()
    assert.equal(conversionCart.lines.length, 1)
    assert.equal(conversionCart.lines[0].sellerId, 'kiyi', 'the selected purchase is from the Kiyi boutique')
    assert.equal(Object.hasOwn(conversionCart, 'campaignId'), false, 'the cart API keeps internal campaign IDs private')
    checkoutDb = new Pool({
      host: 'checkout-db', database: 'checkout', user: 'checkout', password: process.env.CHECKOUT_TEST_DB_PASSWORD,
    })
    const conversionAttribution = await checkoutDb.query(
      'SELECT campaign_id FROM carts WHERE id=$1', [conversionCart.id])
    assert.equal(conversionAttribution.rows[0]?.campaign_id, instagram.id,
      'the empty basket captures the opened Instagram campaign on its first successful UI add')
    const sourceLink = await promotionsDb.query('SELECT seller_id,offer_id FROM share_links WHERE id=$1', [instagram.id])
    assert.equal(sourceLink.rows[0]?.seller_id, 'deniz', 'the social report belongs to the source Deniz boutique')
    assert.equal(sourceLink.rows[0]?.offer_id, denizOffer.id)

    await anonymous.goto('/cart')
    await anonymous.getByRole('heading', { name: 'Delivery address', exact: true }).waitFor()
    await anonymous.getByRole('button', { name: 'Add address', exact: true }).click()
    await anonymous.getByLabel('Recipient name').fill('Synthetic Social Shopper')
    await anonymous.getByLabel('Phone number').fill('+905551112233')
    await anonymous.getByLabel('City').fill('İstanbul')
    await anonymous.getByLabel('District').fill('Kadıköy')
    await anonymous.getByLabel('Neighborhood').fill('Moda')
    await anonymous.getByLabel('Postal code').fill('34710')
    await anonymous.getByLabel('Street address').fill('Test Sokak 12')
    await anonymous.getByLabel('Apartment, floor, or unit').fill('Daire 3')
    await anonymous.getByLabel('Delivery instructions').fill('Synthetic social checkout')
    const addressSave = anonymous.waitForResponse(response =>
      new URL(response.url()).pathname === '/api/v1/customer/addresses' && response.request().method() === 'POST',
    { timeout: 15000 })
    await anonymous.getByRole('button', { name: 'Save address', exact: true }).click()
    assert.equal((await addressSave).status(), 201, 'the customer saves a delivery address through the cart UI')
    await anonymous.getByText('Address saved.', { exact: true }).waitFor()
    await assertCheckoutResponsiveActions(anonymous, 'cart quote action', ['Review quote'])

    const quoteResponsePromise = anonymous.waitForResponse(response =>
      new URL(response.url()).pathname === '/api/v1/checkout/quote' && response.request().method() === 'POST',
    { timeout: 15000 })
    await anonymous.getByRole('button', { name: 'Review quote', exact: true }).click()
    const quoteResponse = await quoteResponsePromise
    assert.equal(quoteResponse.status(), 200, 'the shopper requests a checkout quote through the cart UI')
    await anonymous.getByRole('heading', { name: 'Checkout quote', exact: true }).waitFor()
    const savedQuote = await anonymous.evaluate(() => {
      const entry = Object.entries(sessionStorage).find(([key]) => key.startsWith('moda.checkout.'))
      return entry ? JSON.parse(entry[1]).quote : null
    })
    assert.ok(savedQuote?.quoteId, 'the quote is saved by the storefront')
    assert.equal(savedQuote.syntheticPricing, true, 'the checkout uses synthetic local pricing')
    assert.equal(savedQuote.sellerGroups.length, 1)
    assert.equal(savedQuote.sellerGroups[0].sellerId, 'kiyi', 'the quoted purchase remains under Kiyi')
    await assertCheckoutResponsiveActions(anonymous, 'cart stock-reservation action', ['Reserve stock'])
    const quotedCampaignResponse = await seller.request.get('/api/v1/seller/share-links', { headers })
    assert.equal(quotedCampaignResponse.status(), 200)
    const quoteReport = (await quotedCampaignResponse.json()).items.find(item => item.id === instagram.id)
    assert.ok(quoteReport)
    assert.equal(quoteReport.quotesCreated, beforeConversion.quotesCreated + 1,
      'the seller aggregate records one newly created quote')
    assert.equal(quoteReport.confirmedOrders, 0, 'a quote alone does not count as a paid conversion')

    const acceptedOrderResponsePromise = anonymous.waitForResponse(response =>
      new URL(response.url()).pathname === '/api/v1/orders' && response.request().method() === 'POST',
    { timeout: 15000 })
    await anonymous.getByRole('button', { name: 'Reserve stock', exact: true }).click()
    const acceptedOrderResponse = await acceptedOrderResponsePromise
    assert.equal(acceptedOrderResponse.status(), 202, 'the checkout UI submits the quote for stock reservation')
    await anonymous.waitForURL(url => /^\/orders\/[0-9a-f-]+$/i.test(url.pathname), { timeout: 15000 })
    const orderPath = new URL(anonymous.url()).pathname
    conversionOrderId = orderPath.split('/').pop()
    assert.match(conversionOrderId, /^[0-9a-f-]{36}$/i, 'the checkout UI opens the created order by its ID')
    checkpoint(`order accepted; response status=${acceptedOrderResponse.status()} order URL verified`)
    await anonymous.getByRole('heading', { name: 'Stock reserved', exact: true }).waitFor({ timeout: 20000 })
    await anonymous.getByRole('heading', { name: 'Local sandbox payment', exact: true }).waitFor()
    await anonymous.getByText('This is a local test flow. No real money is charged.', { exact: true }).waitFor()
    await assertCheckoutResponsiveActions(anonymous, 'pending-payment Order page', ['Start test payment'])

    const attemptResponsePromise = anonymous.waitForResponse(response =>
      new URL(response.url()).pathname === `/api/v1/orders/${conversionOrderId}/payment-attempts` &&
      response.request().method() === 'POST', { timeout: 15000 })
    await anonymous.getByRole('button', { name: 'Start test payment', exact: true }).click()
    const attemptResponse = await attemptResponsePromise
    assert.equal(attemptResponse.status(), 200, 'the customer starts a local payment from the order UI')
    const localAttempt = await attemptResponse.json()
    assert.equal(localAttempt.provider, 'local_simulator')
    assert.equal(localAttempt.status, 'pending')
    assert.equal(localAttempt.amountMinor, savedQuote.payableTotalMinor)
    conversionPaymentAttemptId = localAttempt.attemptId
    await assertCheckoutResponsiveActions(anonymous, 'pending local capture action', ['Simulate successful payment'])

    const pendingPaymentReportResponse = await seller.request.get('/api/v1/seller/share-links', { headers })
    assert.equal(pendingPaymentReportResponse.status(), 200)
    const pendingPaymentReport = (await pendingPaymentReportResponse.json()).items.find(item => item.id === instagram.id)
    assert.equal(pendingPaymentReport.paymentAttemptsStarted, beforeConversion.paymentAttemptsStarted + 1)
    assert.equal(pendingPaymentReport.paymentAttemptsCaptured, beforeConversion.paymentAttemptsCaptured)
    assert.equal(pendingPaymentReport.confirmedOrders, 0,
      'a pending local payment attempt is not reported as a conversion')

    const captureResponsePromise = anonymous.waitForResponse(response =>
      new URL(response.url()).pathname === `/api/v1/orders/${conversionOrderId}/payment-attempts/${localAttempt.attemptId}/simulate` &&
      response.request().method() === 'POST', { timeout: 15000 })
    await anonymous.getByRole('button', { name: 'Simulate successful payment', exact: true }).click()
    const captureResponse = await captureResponsePromise
    assert.equal(captureResponse.status(), 200, 'the customer captures the local payment through the order UI')
    await anonymous.getByRole('heading', { name: 'Order confirmed', exact: true }).waitFor({ timeout: 20000 })
    checkpoint('synthetic share-link checkout and local capture completed')

    const otherSeller = await newPage()
    checkpoint('second seller sign-in started')
    await signInPage(otherSeller, 'kiyi', process.env.MODA_KIYI_PASSWORD || 'kiyi-local')
    checkpoint('second seller sign-in completed')
    const otherLinksResponse = await otherSeller.request.get('/api/v1/seller/share-links', { headers })
    assert.equal(otherLinksResponse.status(), 200)
    assert.equal((await otherLinksResponse.json()).items.length, 0, 'a second seller cannot inspect the first seller campaigns')
    const foreignOfferCreate = await otherSeller.request.post('/api/v1/seller/share-links', {
      headers, data: { offerId: denizOffer.id, channel: 'instagram' },
    })
    assert.equal(foreignOfferCreate.status(), 404, 'a second seller cannot create a link for the first seller offer')

    const finalReport = await (await seller.request.get('/api/v1/seller/share-links', { headers })).json()
    const finalLink = finalReport.items.find(item => item.id === instagram.id)
    assert.equal(finalLink.productPageLoads, 5,
      'the initial link, selected-size reload, sign-in return, second boutique listing and conversion visit count as raw page loads')
    assert.equal(finalLink.categoryId, categorySnapshot.categoryId, 'the stable category ID survives a localized category edit')
    assert.equal(finalLink.categoryName, 'Pantolon', 'the report retains the category label captured when the campaign was created')
    const fitBySize = Object.fromEntries(finalLink.fitVariants.map(item => [item.variantLabel, item]))
    assert.equal(fitBySize.S?.sizeSelections, 4, 'size selection counts are grouped under the selected S variant')
    assert.equal(fitBySize.M?.sizeSelections, 3, 'size selection counts are grouped under the selected M variant')
    assert.equal(fitBySize.S?.measurementGuideOpens, 3, 'guide opens are grouped under the selected S variant')
    assert.equal(fitBySize.M?.measurementGuideOpens, 3, 'guide opens are grouped under the selected M variant')
    assert.equal(finalLink.successfulCartAdds, 2, 'the seller aggregate records both first-touch cart additions')
    assert.equal(finalLink.quotesCreated, 1, 'the seller aggregate records the newly created quote once')
    assert.equal(finalLink.paymentAttemptsStarted, 1, 'the seller aggregate records the local attempt once')
    assert.equal(finalLink.paymentAttemptsFailed, 0)
    assert.equal(finalLink.paymentAttemptsCaptured, 1, 'the local capture is counted once')
    assert.equal(finalLink.confirmedOrders, 1, 'a captured and confirmed order becomes one seller-report conversion')
    const purchasedKiyi = finalLink.purchasedBoutiques.find(item => item.sellerId === 'kiyi')
    assert.equal(purchasedKiyi?.confirmedOrders, 1, 'the report attributes the purchased seller order to Kiyi')
    assert.equal(finalLink.purchasedBoutiques.length, 1, 'the converted campaign has one purchased boutique aggregate')
    assert.equal(finalLink.purchasedBoutiques.some(item => item.sellerId === 'deniz'), false,
      'the source Deniz boutique remains distinct from the purchased Kiyi boutique')
    const finalReportText = JSON.stringify(finalReport)
    assert.equal(finalReportText.includes(instagramCode), false, 'the seller report never exposes the raw campaign code')
    assert.equal(finalReportText.includes(accountEmail), false, 'the seller report never exposes the customer email')
    assert.equal(finalReportText.includes('Synthetic Social Shopper'), false, 'the seller report never exposes the customer name')
    assert.equal(finalReportText.includes('+905551112233'), false, 'the seller report never exposes the customer phone')
    assert.equal(finalReportText.includes('Test Sokak 12'), false, 'the seller report never exposes the customer address')
    assert.equal(finalReportText.includes(conversionOrderId), false, 'the seller report never exposes the order ID')
    assert.equal(/customerId|customerName|orderId|orderNumber|@example\.test/i.test(finalReportText), false,
      'the seller report contains no customer or order identity fields')
    assert.equal(finalLink.fitVariantsHasMore, false)
    assert.equal(finalLink.fitVariantsOmitted, 0)
    const revokedLink = finalReport.items.find(item => item.id === tiktok.id)
    assert.equal(revokedLink.productPageLoads, 1, 'revoked-link visits do not change the aggregate')
    await writeFile('/teststate/social-links.json', JSON.stringify({
      linkId: instagram.id, productPageLoads: finalLink.productPageLoads, codeDigest,
      categoryId: finalLink.categoryId, categoryName: finalLink.categoryName, fitVariants: finalLink.fitVariants,
      successfulCartAdds: finalLink.successfulCartAdds, quotesCreated: finalLink.quotesCreated,
      paymentAttemptsStarted: finalLink.paymentAttemptsStarted,
      paymentAttemptsFailed: finalLink.paymentAttemptsFailed,
      paymentAttemptsCaptured: finalLink.paymentAttemptsCaptured,
      confirmedOrders: finalLink.confirmedOrders, purchasedBoutiques: finalLink.purchasedBoutiques,
      conversionOrderId, conversionPaymentAttemptId,
    }), 'utf8')
    capPrefix = 'cap-' + runId
    const capRows = await promotionsDb.query(`
      INSERT INTO share_links
        (id,seller_id,offer_id,variant_id,product_slug,channel,campaign_code_hash,category_id,category_name,created_at)
      SELECT gen_random_uuid(),$1,$2,$3,$4||'-'||series.i,'instagram',
        decode(md5($4||'-code-a-'||series.i::text)||md5($4||'-code-b-'||series.i::text),'hex'),
        $5,$6,clock_timestamp()+interval '1 day'+make_interval(secs=>series.i)
      FROM generate_series(1,501) AS series(i)
      RETURNING id
    `, ['deniz', denizOffer.id, variant.id, capPrefix, categorySnapshot.categoryId, categorySnapshot.categoryName])
    assert.equal(capRows.rowCount, 501)
    capRowsInserted = true
    const historicalFitRows = await promotionsDb.query(`
      INSERT INTO campaign_fit_aggregates
        (campaign_id,selected_variant_id,selected_variant_label,size_selection_count,measurement_guide_open_count)
      SELECT $1,gen_random_uuid(),'Z historical size '||lpad(series.i::text,3,'0'),1,0
      FROM generate_series(1,51) AS series(i)
      RETURNING selected_variant_id
    `, [instagram.id])
    assert.equal(historicalFitRows.rowCount, 51)
    syntheticFitVariantIds = historicalFitRows.rows.map(row => row.selected_variant_id)
    const reportedIds = new Set()
    let cursor = null
    let firstCappedPage
    let oldestSyntheticLink
    let reachedFinalPage = false
    let cappedFitReport
    let cappedCampaignPage
    let reportedRowCount = 0
    for (let pageIndex = 0; pageIndex < 20; pageIndex++) {
      const path = '/api/v1/seller/share-links' + (cursor ? '?cursor=' + encodeURIComponent(cursor) : '')
      const pageResponse = await seller.request.get(path, { headers })
      assert.equal(pageResponse.status(), 200)
      const page = await pageResponse.json()
      assert.ok(page.items.length <= 100, 'each seller share-link page is bounded to 100 rows')
      if (pageIndex === 0) {
        firstCappedPage = page
        assert.equal(page.items[0].productSlug, capPrefix + '-501',
          'the first page returns newest links in deterministic descending order')
        assert.ok(page.hasMore && page.nextCursor, 'the first page exposes a cursor for older links')
        const invalidCursor = await seller.request.get('/api/v1/seller/share-links?cursor=not-valid', { headers })
        assert.equal(invalidCursor.status(), 400, 'malformed pagination cursors are rejected explicitly')
      }
      for (const item of page.items) {
        assert.equal(reportedIds.has(item.id), false, 'cursor traversal does not duplicate a share link')
        reportedIds.add(item.id)
        reportedRowCount++
        if (item.productSlug === capPrefix + '-1') oldestSyntheticLink = item
        if (item.id === instagram.id) {
          cappedFitReport = item
          cappedCampaignPage = pageIndex + 1
        }
      }
      if (!page.hasMore) {
        assert.equal(page.nextCursor, null, 'the final page has no further cursor')
        reachedFinalPage = true
        break
      }
      assert.ok(page.nextCursor, 'every page with more links provides its next cursor')
      cursor = page.nextCursor
    }
    assert.ok(reachedFinalPage, 'bounded cursor traversal reaches the last seller page')
    assert.ok(firstCappedPage)
    assert.equal(reportedIds.size, reportedRowCount, 'each aggregate row is visited exactly once')
    const insertedCapIds = await promotionsDb.query(
      'SELECT id FROM share_links WHERE seller_id=$1 AND product_slug LIKE $2', ['deniz', capPrefix + '-%'])
    assert.equal(insertedCapIds.rowCount, 501)
    assert.ok(insertedCapIds.rows.every(row => reportedIds.has(row.id)),
      'all 501 older and newer links remain reachable through cursor pages')
    assert.ok(cappedFitReport, 'the original campaign remains reachable on an older cursor page')
    assert.equal(cappedFitReport.fitVariants.length, 50, 'nested historical fit aggregates stay bounded to 50 rows')
    assert.equal(cappedFitReport.fitVariantsHasMore, true, 'the seller report flags omitted historical fit rows')
    assert.equal(cappedFitReport.fitVariantsOmitted, 3, 'the fit report states the exact number of omitted aggregate rows')
    assert.ok(cappedFitReport.fitVariants.some(item => item.variantId === campaignVariants.M.variantId && item.sizeSelections === 3),
      'the bounded historical fit report retains the original size counts')
    assert.ok(cappedFitReport.fitVariants.some(item => item.variantId === campaignVariants.S.variantId && item.sizeSelections === 4),
      'the bounded historical fit report retains the changed-size counts')
    const persistedSocialState = JSON.parse(await readFile('/teststate/social-links.json', 'utf8'))
    await writeFile('/teststate/social-links.json', JSON.stringify({
      ...persistedSocialState,
      fitVariants: cappedFitReport.fitVariants,
      fitVariantsHasMore: cappedFitReport.fitVariantsHasMore,
      fitVariantsOmitted: cappedFitReport.fitVariantsOmitted,
      syntheticFitVariantIds,
      capPrefix,
      campaignPage: cappedCampaignPage,
    }), 'utf8')
    assert.ok(oldestSyntheticLink, 'the oldest synthetic link is available on a later page')
    const revokeOlderLink = await seller.request.post('/api/v1/seller/share-links/' + oldestSyntheticLink.id + '/revoke', {
      headers, data: {},
    })
    assert.equal(revokeOlderLink.status(), 204, 'a seller can revoke a link from an older cursor page')
    const revokedOlder = await promotionsDb.query('SELECT revoked_at FROM share_links WHERE id=$1', [oldestSyntheticLink.id])
    assert.ok(revokedOlder.rows[0]?.revoked_at, 'the older link revocation is persisted')

    await seller.setViewportSize({ width: 320, height: 844 })
    await seller.getByRole('button', { name: 'Refresh', exact: true }).click()
    await seller.getByText('/products/' + capPrefix + '-501', { exact: false }).waitFor()
    const olderButton = seller.getByRole('button', { name: 'Older links', exact: true })
    await olderButton.waitFor()
    await olderButton.click()
    await seller.getByText('/products/' + capPrefix + '-401', { exact: false }).waitFor()
    await seller.getByRole('button', { name: 'Newer links', exact: true }).click()
    await seller.getByText('/products/' + capPrefix + '-501', { exact: false }).waitFor()
    assert.equal(await seller.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true,
      'the bounded report page controls remain usable without horizontal overflow at mobile width')
    const secondSellerCapResponse = await otherSeller.request.get('/api/v1/seller/share-links', { headers })
    assert.deepEqual(await secondSellerCapResponse.json(), { items: [], hasMore: false, nextCursor: null },
      'cursor pages remain seller-scoped')
    fitRowsPersistForRestart = true
    capRowsPersistForRestart = true
    console.log('Verified social seller isolation, one-time opaque code, exact anonymous deep link, safe registration return, aggregate views and responsive keyboard access:', slug)
    await anonymous.close()
    await otherSeller.close()
    await seller.close()
  }
} finally {
  if (disabledOfferState && inventoryDb)
    await inventoryDb.query('UPDATE offers SET is_active=$1 WHERE id=$2',
      [disabledOfferState.isActive, disabledOfferState.id])
  if (syntheticFitVariantIds.length && !fitRowsPersistForRestart)
    await promotionsDb.query('DELETE FROM campaign_fit_aggregates WHERE selected_variant_id=ANY($1::uuid[])',
      [syntheticFitVariantIds])
  if (capRowsInserted && capPrefix && !capRowsPersistForRestart)
    await promotionsDb.query('DELETE FROM share_links WHERE seller_id=$1 AND product_slug LIKE $2', ['deniz', capPrefix + '-%'])
  await checkoutDb?.end()
  await inventoryDb?.end()
  await browser.close()
  await catalogDb.end()
  await promotionsDb.end()
}
