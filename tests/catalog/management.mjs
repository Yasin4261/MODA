import assert from 'node:assert/strict'
import { chromium } from 'playwright'

const baseURL = 'http://storefront'
const runId = process.env.MODA_TEST_SLUG
assert.ok(runId && /^[a-z0-9-]+$/.test(runId), 'Set MODA_TEST_SLUG to a unique run identifier')
const slug = runId + '-photo-' + Date.now().toString(36)
const name = 'Catalog photo fixture ' + slug
const headers = { 'X-Moda-Request': '1' }
const adminProducts = '/api/v1/admin/products'
const publicProduct = '/api/catalog/products/' + slug + '?lang=en'
const browser = await chromium.launch()

async function login(account) {
  const page = await browser.newPage({ baseURL, viewport: { width: 390, height: 844 } })
  await page.goto('/sign-in')
  await page.getByRole('button', { name: 'English' }).click()
  await page.getByLabel('Account', { exact: true }).fill(account)
  await page.getByLabel('Password', { exact: true }).fill(process.env['MODA_' + account.toUpperCase() + '_PASSWORD'] || account + '-local')
  await page.getByRole('button', { name: 'Sign in', exact: true }).click()
  await page.getByRole('button', { name: 'Sign out', exact: true }).waitFor()
  return page
}

try {
  const admin = await login('admin')
  const seller = await login('deniz')
  const mobile = await browser.newPage({ baseURL, viewport: { width: 320, height: 844 }, isMobile: true, hasTouch: true })
  const photo = { url: '/catalog/canvas-tote.jpg', altText: 'Canvas photo fixture', sortOrder: 0 }
  const draft = {
    slug,
    translations: { en: { name, category: 'Accessories' }, tr: { name: 'Katalog fotoğrafı ' + runId, category: 'Aksesuar' } },
    variants: [{ label: 'Small', active: true }, { label: 'Large', active: true }],
    images: [photo],
  }
  await admin.getByLabel('Product name (Turkish)').fill(draft.translations.tr.name)
  await admin.getByLabel('Category (Turkish)').fill(draft.translations.tr.category)
  await admin.getByLabel('Product name (English)').fill(name)
  await admin.getByLabel('Category (English)').fill(draft.translations.en.category)
  await admin.getByLabel('URL slug').fill(slug)
  await admin.getByLabel('Sizes, separated by commas').fill('Small, Large')
  await admin.getByLabel('Product photo URL', { exact: true }).fill(photo.url)
  await admin.getByLabel('Product photo alt text', { exact: true }).fill(photo.altText)
  const creation = admin.waitForResponse(response => response.url().endsWith(adminProducts + '/drafts'))
  await admin.getByRole('button', { name: 'Save draft', exact: true }).click()
  const created = await creation
  assert.equal(created.status(), 201)
  const { id } = await created.json()
  const editPath = adminProducts + '/' + id
  assert.equal((await mobile.request.get(publicProduct)).status(), 404)
  await admin.getByText('Draft saved.', { exact: true }).waitFor()
  await admin.getByRole('button', { name: 'Preview', exact: true }).click()
  const previewRegion = admin.getByRole('region', { name: 'Preview', exact: true })
  await previewRegion.getByRole('heading', { name, exact: true }).waitFor()
  await previewRegion.getByRole('img', { name: photo.altText, exact: true }).waitFor()
  assert.ok(await admin.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth))
  const preview = await admin.request.get(editPath + '/preview?lang=en')
  assert.equal(preview.status(), 200)
  const previewProduct = await preview.json()
  assert.equal(previewProduct.name, name)
  assert.equal(previewProduct.isPreview, true)
  assert.equal(previewProduct.images[0].url, photo.url)
  assert.equal((await seller.request.post(editPath + '/publish', { headers })).status(), 403)
  const publication = admin.waitForResponse(response => response.url().endsWith(editPath + '/publish'))
  await admin.getByRole('button', { name: 'Publish draft', exact: true }).click()
  assert.equal((await publication).status(), 204)

  await mobile.goto('/')
  await mobile.getByRole('button', { name: 'English' }).click()
  await mobile.getByLabel('Search products').fill(name)
  const card = mobile.locator('article').filter({ has: mobile.getByRole('heading', { name, exact: true }) })
  await card.locator('img').waitFor()
  assert.ok(await card.locator('img').evaluate(async image => { await image.decode(); return image.naturalWidth > 0 }))
  assert.ok(await mobile.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth))
  await card.getByRole('link', { name, exact: true }).click()
  await mobile.getByRole('heading', { level: 1, name, exact: true }).waitFor()
  const detailPhoto = mobile.getByRole('img', { name: photo.altText, exact: true })
  assert.ok(await detailPhoto.evaluate(async image => { await image.decode(); return image.naturalWidth > 0 }))
  assert.ok(await mobile.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth))

  const published = await (await mobile.request.get(publicProduct)).json()
  const small = published.variants.find(variant => variant.label === 'Small')
  const large = published.variants.find(variant => variant.label === 'Large')
  const revision = { ...draft, variants: [{ id: small.id, label: 'Compact', active: true }, { id: large.id, label: 'Large', active: false }], images: [] }
  assert.equal((await admin.request.put(editPath + '/draft', { headers, data: revision })).status(), 204)
  const beforeRepublish = await (await mobile.request.get(publicProduct)).json()
  assert.equal(beforeRepublish.variants.find(variant => variant.id === small.id).label, 'Small')
  assert.equal(beforeRepublish.images.length, 1)
  assert.equal((await admin.request.post(editPath + '/publish', { headers })).status(), 204)
  const republished = await (await mobile.request.get(publicProduct)).json()
  assert.deepEqual(republished.variants.map(variant => [variant.id, variant.label]), [[small.id, 'Compact']])
  assert.deepEqual(republished.images, [])
  await mobile.reload()
  await mobile.getByText('Photo unavailable', { exact: true }).waitFor()
  await admin.reload()
  await admin.getByRole('button', { name: 'Edit product · ' + slug, exact: true }).click()
  const archiving = admin.waitForResponse(response => response.url().endsWith(editPath + '/archive'))
  await admin.getByRole('button', { name: 'Archive product', exact: true }).click()
  assert.equal((await archiving).status(), 204)
  assert.equal((await mobile.request.get(publicProduct)).status(), 404)

  console.log('Verified catalog preview, publish, variant edits, photos and archive:', slug)
} finally {
  await browser.close()
}
