import assert from 'node:assert/strict'
import { chromium } from 'playwright'
import { signInPage } from './mfa.mjs'

const baseURL = 'http://storefront'
const runId = process.env.MODA_TEST_SLUG
assert.ok(runId && /^[a-z0-9-]+$/.test(runId), 'Set MODA_TEST_SLUG to a unique run identifier')
const slug = runId + '-photo-' + Date.now().toString(36)
const name = 'Catalog photo fixture ' + slug
const headers = { 'X-Moda-Request': '1' }
const adminProducts = '/api/v1/admin/products'
const publicProduct = '/api/catalog/products/' + slug + '?lang=en'
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })

async function login(account) {
  const page = await browser.newPage({ baseURL, viewport: { width: 390, height: 844 } })
  await signInPage(page, account, process.env['MODA_' + account.toUpperCase() + '_PASSWORD'] || account + '-local')
  return page
}

try {
  const admin = await login('admin')
  const adminEvents = []
  admin.on('pageerror', error => adminEvents.push('pageerror ' + error.message))
  admin.on('response', response => {
    if (response.url().includes('/api/v1/admin/products')) adminEvents.push('response ' + response.status() + ' ' + response.url())
  })
  const seller = await login('deniz')
  const mobile = await browser.newPage({ baseURL, viewport: { width: 320, height: 844 }, isMobile: true, hasTouch: true })
  const imageEvents = []
  mobile.on('requestfailed', request => {
    if (request.url().includes('/catalog/')) imageEvents.push('failed ' + request.url() + ' ' + request.failure()?.errorText)
  })
  mobile.on('response', response => {
    if (response.url().includes('/catalog/')) imageEvents.push('response ' + response.status() + ' ' + response.url())
  })
  const photo = { url: '/catalog/canvas-tote.jpg', altText: 'Canvas photo fixture', sortOrder: 0 }
  const brokenPhoto = { url: '/catalog/missing-gallery-' + slug + '.jpg', altText: 'Broken gallery photo fixture', sortOrder: 8 }
  const finalPhoto = { url: '/catalog/everyday-sneakers.jpg', altText: 'Sneakers photo fixture', sortOrder: 9 }
  const draft = {
    slug,
    translations: { en: { name, category: 'Accessories' }, tr: { name: 'Katalog fotoğrafı ' + runId, category: 'Aksesuar' } },
    variants: [{ label: 'Small', active: true }, { label: 'Large', active: true }],
    images: [photo],
    reason: 'Create a draft for Catalog management verification',
  }
  await admin.getByLabel('Product name (Turkish)').fill(draft.translations.tr.name)
  await admin.getByLabel('Category (Turkish)').fill(draft.translations.tr.category)
  await admin.getByLabel('Product name (English)').fill(name)
  await admin.getByLabel('Category (English)').fill(draft.translations.en.category)
  await admin.getByLabel('URL slug').fill(slug)
  await admin.getByLabel('Sizes, separated by commas').fill('Small, Large')
  await admin.getByLabel('Product photo URL', { exact: true }).fill(photo.url)
  await admin.getByLabel('Product photo alt text', { exact: true }).fill(photo.altText)
  await admin.getByLabel('Change reason').fill(draft.reason)
  const creation = admin.waitForResponse(response => response.url().endsWith(adminProducts + '/drafts'))
  await admin.getByRole('button', { name: 'Save draft', exact: true }).click()
  const created = await creation
  assert.equal(created.status(), 201)
  const { id } = await created.json()
  const editPath = adminProducts + '/' + id
  const location = created.headers().location
  assert.ok(location, 'draft creation returns the created resource Location')
  assert.equal(new URL(location, baseURL).pathname, editPath + '/preview')
  assert.equal((await mobile.request.get(publicProduct)).status(), 404)
  await admin.getByText('Draft saved.', { exact: true }).waitFor()
  await admin.getByRole('button', { name: 'Preview', exact: true }).click()
  try {
    await admin.getByText('Preview ready.', { exact: true }).waitFor({ timeout: 10000 })
  } catch (error) {
    const statuses = await admin.locator('[role="status"]').allTextContents().catch(() => [])
    const alerts = await admin.locator('[role="alert"]').allTextContents().catch(() => [])
    throw new Error(`${error instanceof Error ? error.message : error}\nAdmin diagnostics: ${JSON.stringify({ adminEvents, statuses, alerts })}`)
  }
  const previewRegion = admin.getByRole('region', { name: 'Preview', exact: true })
  await previewRegion.getByRole('heading', { name, exact: true }).waitFor({ timeout: 10000 })
  await previewRegion.getByRole('img', { name: photo.altText, exact: true }).waitFor()
  assert.ok(await admin.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth))
  const preview = await admin.request.get(editPath + '/preview?lang=en')
  assert.equal(preview.status(), 200)
  const previewProduct = await preview.json()
  assert.equal(previewProduct.name, name)
  assert.equal(previewProduct.isPreview, true)
  assert.equal(previewProduct.images[0].url, photo.url)

  await admin.getByRole('button', { name: 'Edit product · ' + slug, exact: true }).click()
  const editor = admin.locator('.product-editor')
  await editor.waitFor()
  await editor.getByRole('button', { name: 'Add photo', exact: true }).click()
  await editor.getByRole('button', { name: 'Add photo', exact: true }).click()
  const photoRows = editor.locator('.image-row')
  assert.equal(await photoRows.count(), 3)
  const photoInput = (row, field) => photoRows.nth(row).getByLabel(field + ' ' + (row + 1), { exact: true })

  // Enter photos in an order that differs from their configured sort values.
  await photoInput(0, 'Product photo URL').fill(finalPhoto.url)
  await photoInput(0, 'Product photo alt text').fill(finalPhoto.altText)
  await photoRows.nth(0).getByLabel('Sort order', { exact: true }).fill(String(finalPhoto.sortOrder))
  await photoInput(1, 'Product photo URL').fill(brokenPhoto.url)
  await photoInput(1, 'Product photo alt text').fill(brokenPhoto.altText)
  await photoRows.nth(1).getByLabel('Sort order', { exact: true }).fill(String(brokenPhoto.sortOrder))
  await photoInput(2, 'Product photo URL').fill(photo.url)
  await photoInput(2, 'Product photo alt text').fill(photo.altText)
  await photoRows.nth(2).getByLabel('Sort order', { exact: true }).fill('7')
  await editor.getByLabel('Change reason', { exact: true }).fill('Set explicit photo order for gallery verification')
  await editor.getByRole('button', { name: 'Save draft', exact: true }).click()
  try {
    await editor.getByText('Draft saved.', { exact: true }).waitFor({ timeout: 10000 })
  } catch (error) {
    const statuses = await editor.getByRole('status').allTextContents().catch(() => [])
    const invalidControls = await editor.locator(':invalid').evaluateAll(controls => controls.map(control => ({
      label: control.getAttribute('aria-label') || control.labels?.[0]?.textContent,
      value: control.value,
      validity: control.validationMessage,
    }))).catch(() => [])
    throw new Error(`${error instanceof Error ? error.message : error}\nGallery save diagnostics: ${JSON.stringify({ statuses, invalidControls, adminEvents })}`)
  }
  const orderedPreviewResponse = await admin.request.get(editPath + '/preview?lang=en', { headers })
  assert.equal(orderedPreviewResponse.status(), 200)
  const orderedPreview = await orderedPreviewResponse.json()
  assert.deepEqual(orderedPreview.images.map(image => image.url), [photo.url, brokenPhoto.url, finalPhoto.url],
    'draft preview follows the administrator-assigned image order')
  assert.deepEqual(orderedPreview.images.map(image => image.sortOrder), [7, 8, 9])

  assert.equal((await seller.request.post(editPath + '/publish', { headers })).status(), 403)
  await editor.locator('form textarea').last().fill('Publish the ordered gallery test product')
  const publication = admin.waitForResponse(response => response.url().endsWith(editPath + '/publish'))
  await editor.getByRole('button', { name: 'Publish', exact: true }).click()
  assert.equal((await publication).status(), 204)
  const publishedListing = await (await seller.request.get(publicProduct)).json()
  const listing = await seller.request.post('/api/v1/seller/offers', {
    headers, data: { variantId: publishedListing.variants[0].id, terms: { priceMinor: 10000, stock: 3 } },
  })
  assert.equal(listing.status(), 200, 'a boutique lists the published photo fixture')

  await mobile.goto('/')
  await mobile.getByRole('button', { name: 'English' }).click()
  await mobile.getByLabel('Search products').fill(name)
  const card = mobile.locator('article').filter({ has: mobile.getByRole('heading', { name, exact: true }) }).first()
  try {
    await card.locator('img').waitFor({ timeout: 10000 })
  } catch (error) {
    const markup = await card.evaluate(element => element.innerHTML).catch(() => 'card unavailable')
    throw new Error(`${error instanceof Error ? error.message : error}\nPhoto diagnostics: ${JSON.stringify({ imageEvents, markup })}`)
  }
  assert.ok(await card.locator('img').evaluate(async image => { await image.decode(); return image.naturalWidth > 0 }))
  assert.equal(await card.locator('img').getAttribute('src'), photo.url,
    'the catalog card uses the first photo after administrator sorting')
  assert.ok(await mobile.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth))
  await card.locator('a.card-link').click()
  await mobile.getByRole('heading', { level: 1, name, exact: true }).waitFor()
  assert.equal(new URL(mobile.url()).pathname, '/products/' + slug, 'the gallery is checked on the product detail route')
  const gallery = mobile.getByRole('region', { name: 'Photo gallery', exact: true })
  const detailPhoto = gallery.getByRole('img', { name: photo.altText, exact: true })
  assert.ok(await detailPhoto.evaluate(async image => { await image.decode(); return image.naturalWidth > 0 }))
  assert.ok(await mobile.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth))

  const published = await (await mobile.request.get(publicProduct)).json()
  const expectedPhotoUrls = [photo.url, brokenPhoto.url, finalPhoto.url]
  assert.deepEqual(published.images.map(image => image.url), expectedPhotoUrls,
    'the published product preserves the administrator-assigned photo order')
  assert.deepEqual(published.images.map(image => image.sortOrder), [7, 8, 9])

  const photoChoices = gallery.getByRole('group', { name: 'Choose a photo', exact: true })
  const thumbnails = photoChoices.getByRole('button')
  assert.equal(await thumbnails.count(), 3)
  assert.equal(await thumbnails.nth(0).getAttribute('aria-pressed'), 'true')
  assert.equal(await thumbnails.nth(1).getAttribute('aria-pressed'), 'false')

  await gallery.focus()
  await mobile.keyboard.press('ArrowRight')
  await gallery.getByRole('img', { name: 'Photo unavailable', exact: true }).waitFor()
  await mobile.waitForFunction(() => document.querySelector('.gallery-count')?.textContent === '2 of 3')
  assert.equal(await thumbnails.nth(1).getAttribute('aria-pressed'), 'true', 'the broken second photo remains selected')
  assert.equal(await thumbnails.nth(1).getAttribute('aria-label'), 'Show photo 2 of 3, Photo unavailable')

  await mobile.keyboard.press('ArrowRight')
  await gallery.getByRole('img', { name: finalPhoto.altText, exact: true }).waitFor()
  await mobile.waitForFunction(() => document.querySelector('.gallery-count')?.textContent === '3 of 3')
  assert.equal(await thumbnails.nth(2).getAttribute('aria-pressed'), 'true')
  await mobile.keyboard.press('ArrowRight')
  await gallery.getByRole('img', { name: photo.altText, exact: true }).waitFor()
  await mobile.waitForFunction(() => document.querySelector('.gallery-count')?.textContent === '1 of 3')

  await gallery.getByRole('button', { name: 'Previous photo', exact: true }).click()
  await gallery.getByRole('img', { name: finalPhoto.altText, exact: true }).waitFor()
  await mobile.waitForFunction(() => document.querySelector('.gallery-count')?.textContent === '3 of 3')
  await gallery.getByRole('button', { name: 'Next photo', exact: true }).click()
  await gallery.getByRole('img', { name: photo.altText, exact: true }).waitFor()
  await mobile.waitForFunction(() => document.querySelector('.gallery-count')?.textContent === '1 of 3')
  await thumbnails.nth(1).click()
  await gallery.getByRole('img', { name: 'Photo unavailable', exact: true }).waitFor()
  await mobile.waitForFunction(() => document.querySelector('.gallery-count')?.textContent === '2 of 3')
  assert.equal(await thumbnails.nth(1).getAttribute('aria-pressed'), 'true')

  await mobile.getByRole('button', { name: 'Türkçe', exact: true }).click()
  const turkishGallery = mobile.getByRole('region', { name: 'Ürün fotoğraf galerisi', exact: true })
  const turkishThumbnails = turkishGallery.getByRole('group', { name: 'Fotoğraf seçin', exact: true }).getByRole('button')
  await turkishThumbnails.first().waitFor()
  await turkishGallery.getByRole('button', { name: 'Sonraki fotoğraf', exact: true }).waitFor()
  await turkishThumbnails.nth(1).click()
  await turkishGallery.getByRole('img', { name: 'Fotoğraf yok', exact: true }).waitFor()
  await mobile.waitForFunction(() => document.querySelector('.gallery-count')?.textContent === '2 / 3')
  assert.equal(await turkishGallery.getByRole('button', { name: 'Fotoğrafı göster 2 / 3, Fotoğraf yok', exact: true }).getAttribute('aria-pressed'), 'true')
  await mobile.getByRole('button', { name: 'English', exact: true }).click()

  const small = published.variants.find(variant => variant.label === 'Small')
  const large = published.variants.find(variant => variant.label === 'Large')
  const revision = { ...draft, reason: 'Update variant labels and photos for the test', variants: [{ id: small.id, label: 'Compact', active: true }, { id: large.id, label: 'Large', active: false }], images: [photo] }
  assert.equal((await admin.request.put(editPath + '/draft', { headers, data: revision })).status(), 204)
  const beforeRepublish = await (await mobile.request.get(publicProduct)).json()
  assert.equal(beforeRepublish.variants.find(variant => variant.id === small.id).label, 'Small')
  assert.equal(beforeRepublish.images.length, 3)
  assert.equal((await admin.request.post(editPath + '/publish', { headers, data: { reason: 'Publish the revised test product' } })).status(), 204)
  const republished = await (await mobile.request.get(publicProduct)).json()
  assert.deepEqual(republished.variants.map(variant => [variant.id, variant.label]), [[small.id, 'Compact']])
  assert.deepEqual(republished.images.map(image => image.url), [photo.url])
  await mobile.reload()
  assert.equal(new URL(mobile.url()).pathname, '/products/' + slug, 'reloading the published product keeps the detail route')
  const singleImageGallery = mobile.getByRole('region', { name: 'Photo gallery', exact: true })
  await singleImageGallery.getByRole('img', { name: photo.altText, exact: true }).waitFor()
  assert.equal(await singleImageGallery.getByRole('group', { name: 'Photo navigation', exact: true }).count(), 0,
    'a single photo does not show unnecessary gallery navigation')

  const emptyRevision = { ...revision, reason: 'Remove gallery photos for the empty state check', images: [] }
  assert.equal((await admin.request.put(editPath + '/draft', { headers, data: emptyRevision })).status(), 204)
  assert.equal((await admin.request.post(editPath + '/publish', { headers, data: { reason: emptyRevision.reason } })).status(), 204)
  const emptyProduct = await (await mobile.request.get(publicProduct)).json()
  assert.deepEqual(emptyProduct.images, [])
  await mobile.reload()
  assert.equal(new URL(mobile.url()).pathname, '/products/' + slug, 'reloading an image-free product keeps the detail route')
  await mobile.getByRole('region', { name: 'Photo gallery', exact: true }).getByRole('img', { name: 'Photo unavailable', exact: true }).waitFor()
  await admin.reload()
  await admin.getByRole('button', { name: 'Edit product · ' + slug, exact: true }).click()
  await admin.getByLabel('Change reason').fill('Archive the tested catalog product')
  const archiving = admin.waitForResponse(response => response.url().endsWith(editPath + '/archive'))
  await admin.getByRole('button', { name: 'Archive product', exact: true }).click()
  assert.equal((await archiving).status(), 204)
  assert.equal((await mobile.request.get(publicProduct)).status(), 404)

  console.log('Verified catalog preview, publish, variant edits, photos and archive:', slug)
} finally {
  await browser.close()
}
