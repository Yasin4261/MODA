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
const headers = { 'X-Moda-Request': '1' }
const password = 'Local-social-customer-1!'

function checkpoint(stage) {
  console.log(`[social-e2e] ${new Date().toISOString()} ${stage}`)
}
const promotionsDb = new Pool({
  host: 'promotions-db', database: 'promotions', user: 'promotions', password: process.env.PROMOTIONS_TEST_DB_PASSWORD,
})
let checkoutDb
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })

async function newPage() {
  const page = await browser.newPage({ baseURL, viewport: { width: 390, height: 844 } })
  page.setDefaultTimeout(15000)
  await page.addInitScript(() => localStorage.setItem('moda.language', 'en'))
  return page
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
  for (let attempt = 0; attempt < 30; attempt++) {
    const response = await fetch('http://mailpit:8025/api/v1/message/latest')
    if (response.ok) {
      const message = await response.json()
      if (message.To?.some(recipient => recipient.Address === email) && message.Text?.includes('/verify-email')) return message
    }
    await new Promise(resolve => setTimeout(resolve, 300))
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
    const seller = await newPage()
    checkpoint('seller sign-in started')
    await signInPage(seller, 'deniz', process.env.MODA_DENIZ_PASSWORD || 'deniz-local')
    checkpoint('seller sign-in completed')
    const response = await seller.request.get('/api/v1/seller/share-links', { headers })
    assert.equal(response.status(), 200)
    const report = await response.json()
    const link = report.items.find(item => item.id === saved.linkId)
    assert.ok(link, 'the Promotions link survives a service restart')
    assert.equal(link.productPageLoads, saved.productPageLoads)
    assert.equal(link.code, null, 'the raw campaign code is never recoverable from the report')
    assert.equal(link.confirmedOrders, 0)
    const stored = await promotionsDb.query('SELECT encode(campaign_code_hash, \'hex\') AS digest FROM share_links WHERE id=$1', [saved.linkId])
    assert.equal(stored.rows[0]?.digest, saved.codeDigest)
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
    const product = await (await seller.request.get('/api/catalog/products/' + slug + '?lang=en', { headers })).json()
    const variant = product.variants.find(item => item.label === 'M')
    assert.ok(variant, 'the synthetic product has a stable M variant')
    const denizOffer = variant.offers.find(offer => offer.sellerId === 'deniz')
    const kiyiOffer = variant.offers.find(offer => offer.sellerId === 'kiyi')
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
    assert.equal(JSON.stringify((await promotionsDb.query('SELECT to_jsonb(l) AS row FROM share_links l WHERE id=$1', [instagram.id])).rows[0]).includes(instagramCode), false)

    const anonymous = await newPage()
    const sharePagePath = instagram.shareUrl
    let pageViewPosts = 0
    const viewRequests = []
    const viewResponses = []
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
    const alternateVariant = product.variants.find(item => item.id !== variant.id)
    if (alternateVariant) {
      await anonymous.getByRole('radio', { name: alternateVariant.label, exact: true }).click()
      await anonymous.getByRole('radio', { name: alternateVariant.label, exact: true }).waitFor()
      await anonymous.getByRole('radio', { name: 'M', exact: true }).click()
      assert.equal(pageViewPosts, 1, 'selecting sizes within one product-page load does not add more raw page-load events')
    }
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
    assert.equal(new URLSearchParams(verifyUrl.hash.slice(1)).get('returnTo'), sharePagePath,
      'the verification email carries only a fragment return target, including the exact campaign link')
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
      await anonymous.waitForURL(url => url.pathname === '/products/' + slug && url.searchParams.get('variant') === variant.id &&
        url.hash === '#campaign=' + instagramCode, { timeout: 15000 })
    } catch (error) {
      const routeState = await anonymous.evaluate(() => ({
        pathname: location.pathname,
        variantPresent: new URLSearchParams(location.search).has('variant'),
        campaignFragmentPresent: location.hash.startsWith('#campaign='),
      })).catch(() => ({ unavailable: true }))
      throw new Error(`Customer sign-in did not return to the campaign product: ${JSON.stringify(routeState)}`, { cause: error })
    }
    checkpoint('customer returned to campaign product')
    await anonymous.getByRole('button', { name: 'Add to cart', exact: true }).first().waitFor()
    assert.equal((await authReturnView).counted, true, 'the return to the share link records a normal page load')
    const sellerRow = anonymous.getByRole('listitem').filter({ hasText: 'Kıyı Studio' })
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
    const emptied = await anonymous.request.delete('/api/v1/cart/items/' + kiyiOffer.id, { headers })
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

    const wrongTarget = await seller.request.post('/api/v1/share-links/views', {
      headers, data: { code: instagramCode, slug: slug + '-wrong', variantId: variant.id },
    })
    assert.equal((await wrongTarget.json()).counted, false)
    const invalidLinkView = await seller.request.post('/api/v1/share-links/views', {
      headers, data: { code: 'X'.repeat(43), slug, variantId: variant.id },
    })
    assert.equal((await invalidLinkView.json()).counted, false)

    const directRegistration = await seller.request.post('/api/v1/auth/customers/register', {
      headers, data: { email: `unsafe-${runId}@example.test`, password, displayName: 'Unsafe Return', returnTo: 'https://attacker.example/' },
    })
    assert.equal(directRegistration.status(), 400, 'Identity rejects an external return URL')
    const escapedReturn = await seller.request.post('/api/v1/auth/customers/register', {
      headers, data: { email: `escaped-${runId}@example.test`, password, displayName: 'Unsafe Return', returnTo: '//attacker.example/' },
    })
    assert.equal(escapedReturn.status(), 400, 'Identity rejects protocol-relative return paths')

    const revoke = await seller.request.post('/api/v1/seller/share-links/' + tiktok.id + '/revoke', { headers, data: {} })
    assert.equal(revoke.status(), 204)
    const revokedView = await seller.request.post('/api/v1/share-links/views', {
      headers, data: { code: tiktokCode, slug, variantId: variant.id },
    })
    assert.equal((await revokedView.json()).counted, false, 'a revoked code cannot add page-load events')
    const revokedProductView = waitForViewResponse(anonymous, 'Revoked TikTok link')
    await reloadDomContentLoaded(anonymous, tiktok.shareUrl, 'Revoked TikTok product')
    await waitForProductVariant(anonymous, 'M', 'Revoked TikTok product')
    assert.equal((await revokedProductView).counted, false, 'a revoked campaign link still opens its product and variant without counting a load')
    const invalidCode = 'X'.repeat(43)
    const invalidProductView = waitForViewResponse(anonymous, 'Invalid campaign link')
    await reloadDomContentLoaded(anonymous, `/products/${slug}?variant=${variant.id}#campaign=${invalidCode}`, 'Invalid-link product')
    await waitForProductVariant(anonymous, 'M', 'Invalid-link product')
    assert.equal((await invalidProductView).counted, false, 'an invalid campaign code does not block the product or count a load')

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
    assert.equal(finalLink.productPageLoads, 2, 'two loads of the Instagram deep link are counted; no visitor profile is created')
    assert.equal(finalLink.confirmedOrders, 0, 'page visits before a captured/confirmed order do not become conversions')
    const revokedLink = finalReport.items.find(item => item.id === tiktok.id)
    assert.equal(revokedLink.productPageLoads, 1, 'revoked-link visits do not change the aggregate')
    await writeFile('/teststate/social-links.json', JSON.stringify({
      linkId: instagram.id, productPageLoads: finalLink.productPageLoads, codeDigest,
    }), 'utf8')
    console.log('Verified social seller isolation, one-time opaque code, exact anonymous deep link, safe registration return, aggregate views and responsive keyboard access:', slug)
    await anonymous.close()
    await otherSeller.close()
    await seller.close()
  }
} finally {
  await checkoutDb?.end()
  await browser.close()
  await promotionsDb.end()
}
