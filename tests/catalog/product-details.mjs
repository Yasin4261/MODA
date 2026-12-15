import assert from 'node:assert/strict'
import { writeFile } from 'node:fs/promises'
import { randomUUID } from 'node:crypto'
import { chromium } from 'playwright'
import { Pool } from 'pg'
import { signInPage } from './mfa.mjs'

const baseURL = 'http://storefront'
const runId = process.env.MODA_TEST_SLUG
assert.ok(runId && /^[a-z0-9-]+$/.test(runId), 'Set MODA_TEST_SLUG to a unique run identifier')
const slug = runId + '-details-' + randomUUID().slice(0, 8)
const headers = { 'X-Moda-Request': '1' }
const apiPath = '/api/v1/admin/products'
const publicPath = '/api/catalog/products/' + slug
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })
const catalogDb = new Pool({
  host: 'db', database: 'moda', user: 'moda', password: process.env.CATALOG_TEST_DB_PASSWORD,
})

async function login(account) {
  const page = await browser.newPage({ baseURL, viewport: { width: 1280, height: 900 } })
  await signInPage(page, account, process.env['MODA_' + account.toUpperCase() + '_PASSWORD'] || account + '-local')
  return page
}

try {
  const admin = await login('admin')
  const adminEvents = []
  admin.on('response', response => {
    if (response.url().includes('/api/v1/admin/products')) adminEvents.push('response ' + response.status() + ' ' + response.url())
  })
  const draft = {
    slug,
    translations: {
      tr: {
        name: 'Renkli ölçü fixture ' + slug, category: 'Pantolon', color: 'Lacivert', material: 'Pamuklu denim',
        description: 'Yumuşak dokulu düz kesim pantolon.', measurementMethod: 'Belinizi ve kalçanızı mezurayla ölçün.',
      },
      en: {
        name: 'Color and fit fixture ' + slug, category: 'Trousers', color: 'Navy', material: 'Cotton denim',
        description: 'Straight-leg trousers in soft denim.', measurementMethod: 'Measure around your waist and hips.',
      },
    },
    variants: [{ label: 'S', active: true }, { label: 'M', active: true }],
    images: [{ url: '/catalog/cotton-overshirt.jpg', altText: 'Navy cotton trouser fabric', sortOrder: 0 }],
    reason: 'Create bilingual product details and sizing fixture',
  }

  const creation = await admin.request.post(apiPath + '/drafts', { headers, data: draft })
  assert.equal(creation.status(), 201)
  const { id } = await creation.json()

  const caseVariantDrafts = []
  for (const [suffix, category] of [['a', 'İç Giyim'], ['b', '  İÇ   GİYİM  ']]) {
    const categoryDraftResponse = await admin.request.post(apiPath + '/drafts', {
      headers,
      data: {
        slug: slug + '-category-' + suffix,
        translations: {
          tr: { name: 'Kategori normalizasyon fixture ' + suffix, category },
          en: { name: 'Category normalization fixture ' + suffix, category: 'Underwear' },
        },
        variants: [{ label: 'One size', active: true }], images: [],
        reason: 'Verify PostgreSQL category normalization across Turkish casing and whitespace',
      },
    })
    assert.equal(categoryDraftResponse.status(), 201)
    caseVariantDrafts.push((await categoryDraftResponse.json()).id)
  }
  const categoryIds = await catalogDb.query('SELECT id,category_id FROM products WHERE id=ANY($1::uuid[])', [[...caseVariantDrafts]])
  assert.equal(categoryIds.rows.length, 2)
  assert.equal(categoryIds.rows[0].category_id, categoryIds.rows[1].category_id,
    'runtime category creation applies the same PostgreSQL normalization to Turkish case and whitespace variants')
  const invalidBackfill = await catalogDb.query(`
    SELECT p.id FROM products p
    JOIN catalog_categories c ON c.id=p.category_id
    LEFT JOIN product_translations t ON t.product_id=p.id AND t.language='tr'
    WHERE c.category_key<>lower(regexp_replace(btrim(COALESCE(t.category,p.category)), '\\s+', ' ', 'g'))
    LIMIT 1
  `)
  assert.equal(invalidBackfill.rows.length, 0, 'migration backfill category keys match the runtime PostgreSQL normalization')
  const editPath = apiPath + '/' + id
  const storedProducts = await admin.request.get(apiPath, { headers })
  assert.equal(storedProducts.status(), 200)
  const initialContent = (await storedProducts.json()).items.find(product => product.id === id)?.draft
  assert.ok(initialContent, 'the admin draft list contains the new product')

  const invalidSave = await admin.request.put(editPath + '/draft', { headers, data: {
    ...draft,
    reason: 'Reject an incomplete measurement row',
    variants: initialContent.variants.map((variant, index) => ({
      id: variant.id, label: variant.label, active: variant.active,
      measurements: index === 0 ? [{ key: 'waist', labelTr: 'Bel çevresi', labelEn: '', value: 70, unit: 'cm' }] : [],
    })),
  } })
  assert.equal(invalidSave.status(), 400, 'a partially empty measurement row is rejected before persistence')
  const nullRowSave = await admin.request.put(editPath + '/draft', { headers, data: {
    ...draft,
    reason: 'Reject a null measurement row',
    variants: initialContent.variants.map((variant, index) => ({
      id: variant.id, label: variant.label, active: variant.active,
      measurements: index === 0 ? [null] : [],
    })),
  } })
  assert.equal(nullRowSave.status(), 400, 'a null measurement row returns a validation error instead of a server error')
  const duplicateMeasurementsSave = await admin.request.put(editPath + '/draft', { headers, data: {
    ...draft,
    reason: 'Reject a duplicate measurement key',
    variants: initialContent.variants.map((variant, index) => ({
      id: variant.id, label: variant.label, active: variant.active,
      measurements: index === 0 ? [
        { key: 'waist', labelTr: 'Bel çevresi', labelEn: 'Waist', value: 70, unit: 'cm' },
        { key: 'waist', labelTr: 'Bel', labelEn: 'Waist', value: 71, unit: 'cm' },
      ] : [],
    })),
  } })
  assert.equal(duplicateMeasurementsSave.status(), 400, 'duplicate measurement keys are rejected before persistence')
  const invalidValueSave = await admin.request.put(editPath + '/draft', { headers, data: {
    ...draft,
    reason: 'Reject a nonpositive garment measurement',
    variants: initialContent.variants.map((variant, index) => ({
      id: variant.id, label: variant.label, active: variant.active,
      measurements: index === 0 ? [{ key: 'waist', labelTr: 'Bel çevresi', labelEn: 'Waist', value: 0, unit: 'cm' }] : [],
    })),
  } })
  assert.equal(invalidValueSave.status(), 400, 'nonpositive measurement values are rejected before persistence')
  const emptyMeasurementsSave = await admin.request.put(editPath + '/draft', { headers, data: {
    ...draft,
    reason: 'Keep optional size measurements empty',
    variants: initialContent.variants.map(variant => ({ id: variant.id, label: variant.label, active: variant.active, measurements: [] })),
  } })
  assert.equal(emptyMeasurementsSave.status(), 204, 'an empty measurement list remains valid for products without a size chart')

  await admin.reload({ waitUntil: 'domcontentloaded' })
  await admin.getByRole('button', { name: 'Edit product · ' + slug, exact: true }).waitFor()
  await admin.getByRole('button', { name: 'Edit product · ' + slug, exact: true }).click()
  const editor = admin.locator('.product-editor')
  await editor.waitFor()
  assert.equal(await editor.getByLabel('Color', { exact: true }).nth(0).inputValue(), 'Lacivert')
  for (let row = 0; row < 2; row++) {
    await editor.getByRole('button', { name: 'Add measurement', exact: true }).nth(0).click()
    await editor.getByRole('button', { name: 'Add measurement', exact: true }).nth(1).click()
  }
  const measurements = [
    { size: 1, index: 1, key: 'waist', labelTr: 'Bel çevresi', labelEn: 'Waist', value: '70' },
    { size: 1, index: 2, key: 'hip', labelTr: 'Basen çevresi', labelEn: 'Hip', value: '96' },
    { size: 2, index: 1, key: 'waist', labelTr: 'Bel çevresi', labelEn: 'Waist', value: '76.5' },
    { size: 2, index: 2, key: 'hip', labelTr: 'Basen çevresi', labelEn: 'Hip', value: '101.5' },
  ]
  for (const measurement of measurements) {
    const row = editor.locator('.measurement-row').nth((measurement.size - 1) * 2 + measurement.index - 1)
    const suffix = `${measurement.size} ${measurement.index}`
    await row.getByLabel('Measurement key ' + suffix, { exact: true }).fill(measurement.key)
    await row.getByLabel('Measurement label (Turkish) ' + suffix, { exact: true }).fill(measurement.labelTr)
    await row.getByLabel('Measurement label (English) ' + suffix, { exact: true }).fill(measurement.labelEn)
    await row.getByLabel('Value in centimeters ' + suffix, { exact: true }).fill(measurement.value)
  }
  await editor.getByLabel('Change reason', { exact: true }).fill('Add centimeter measurements for the pilot sizes')
  await editor.getByRole('button', { name: 'Save draft', exact: true }).click()
  try {
    await editor.getByText('Draft saved.', { exact: true }).waitFor({ timeout: 10000 })
  } catch (error) {
    const statuses = await editor.getByRole('status').allTextContents().catch(() => [])
    const invalidControls = await editor.locator(':invalid').evaluateAll(controls => controls.map(control => ({
      label: control.getAttribute('aria-label'), value: control.value, validity: control.validity.valid,
    }))).catch(() => [])
    throw new Error(`${error instanceof Error ? error.message : error}\nDraft save diagnostics: ${JSON.stringify({ statuses, invalidControls, adminEvents })}`)
  }

  const englishPreviewResponse = await admin.request.get(editPath + '/preview?lang=en', { headers })
  assert.equal(englishPreviewResponse.status(), 200)
  const englishPreview = await englishPreviewResponse.json()
  assert.equal(englishPreview.color, 'Navy')
  assert.equal(englishPreview.material, 'Cotton denim')
  assert.equal(englishPreview.measurementMethod, 'Measure around your waist and hips.')
  const previewSmall = englishPreview.variants.find(variant => variant.label === 'S')
  const previewMedium = englishPreview.variants.find(variant => variant.label === 'M')
  assert.ok(previewSmall)
  assert.ok(previewMedium)
  assert.deepEqual(previewSmall.measurements.map(measurement => measurement.value), [70, 96])
  assert.deepEqual(previewMedium.measurements.map(measurement => measurement.value), [76.5, 101.5])
  assert.deepEqual(previewMedium.measurements.map(measurement => measurement.key), ['waist', 'hip'],
    'the admin-entered size chart order survives preview')

  await editor.getByRole('button', { name: 'Preview', exact: true }).click()
  await editor.getByText('Preview ready.', { exact: true }).waitFor()
  const previewRegion = editor.getByRole('region', { name: 'Preview', exact: true })
  await previewRegion.getByText(/Navy/).waitFor()
  await previewRegion.getByText(/Cotton denim/).waitFor()
  await previewRegion.getByText(/Waist 76\.5 cm/).waitFor()
  await previewRegion.getByText(/Hip 101\.5 cm/).waitFor()

  await editor.locator('form textarea').last().fill('Publish verified bilingual product details')
  const publish = admin.waitForResponse(response => response.url().endsWith(editPath + '/publish'))
  await editor.getByRole('button', { name: 'Publish', exact: true }).click()
  assert.equal((await publish).status(), 204)

  const publicEnglish = await admin.request.get(publicPath + '?lang=en', { headers })
  assert.equal(publicEnglish.status(), 200)
  const englishProduct = await publicEnglish.json()
  assert.equal(englishProduct.color, 'Navy')
  assert.equal(englishProduct.material, 'Cotton denim')
  assert.equal(englishProduct.description, 'Straight-leg trousers in soft denim.')
  assert.equal(englishProduct.measurementMethod, 'Measure around your waist and hips.')
  const publishedMedium = englishProduct.variants.find(variant => variant.label === 'M')
  assert.ok(publishedMedium)
  assert.equal(publishedMedium.measurements[0].value, 76.5)
  assert.equal(publishedMedium.measurements[0].unit, 'cm')
  assert.deepEqual(publishedMedium.measurements.map(measurement => measurement.key), ['waist', 'hip'],
    'the admin-entered size chart order survives publication')
  const colorSearchResponse = await admin.request.get('/api/v1/products?q=Navy&lang=en', { headers })
  assert.equal(colorSearchResponse.status(), 200)
  assert.ok((await colorSearchResponse.json()).items.some(product => product.slug === slug),
    'seller catalog search also matches product color')
  const publicTurkish = await admin.request.get(publicPath + '?lang=tr', { headers })
  assert.equal(publicTurkish.status(), 200)
  const turkishProduct = await publicTurkish.json()
  assert.equal(turkishProduct.color, 'Lacivert')
  assert.equal(turkishProduct.material, 'Pamuklu denim')
  assert.equal(turkishProduct.description, 'Yumuşak dokulu düz kesim pantolon.')
  assert.equal(turkishProduct.measurementMethod, 'Belinizi ve kalçanızı mezurayla ölçün.')

  const legacy = await admin.request.get('/api/catalog/products/canvas-tote?lang=en', { headers })
  assert.equal(legacy.status(), 200)
  const legacyProduct = await legacy.json()
  assert.ok(!legacyProduct.color && !legacyProduct.material && !legacyProduct.description && !legacyProduct.measurementMethod,
    'legacy products without optional detail fields remain valid')
  assert.ok(legacyProduct.variants.every(variant => Array.isArray(variant.measurements) && variant.measurements.length === 0))

  const customer = await browser.newPage({ baseURL, viewport: { width: 320, height: 844 }, isMobile: true, hasTouch: true })
  await customer.addInitScript(() => localStorage.setItem('moda.language', 'tr'))
  await customer.goto('/products/' + slug, { waitUntil: 'domcontentloaded' })
  await customer.getByRole('heading', { level: 1, name: draft.translations.tr.name, exact: true }).waitFor()
  await customer.getByText('Lacivert', { exact: true }).waitFor()
  await customer.getByText('Pamuklu denim', { exact: true }).waitFor()
  await customer.getByText('Yumuşak dokulu düz kesim pantolon.', { exact: true }).waitFor()
  await customer.locator('.measurement-method').getByText(/Belinizi ve kalçanızı/).waitFor()
  const medium = customer.getByRole('radio', { name: 'M', exact: true })
  await medium.click()
  const mediumRegion = customer.getByRole('region', { name: 'M', exact: true })
  const turkishGuideButton = mediumRegion.getByRole('button', { name: 'Beden ölçülerini göster', exact: true })
  assert.equal(await turkishGuideButton.getAttribute('aria-expanded'), 'false', 'the measurement guide starts collapsed')
  assert.equal(await mediumRegion.locator('.variant-measurements-display').isVisible(), false,
    'measurement values stay hidden until the customer opens the guide')
  await turkishGuideButton.focus()
  await customer.keyboard.press('Enter')
  const openTurkishGuideButton = mediumRegion.getByRole('button', { name: 'Beden ölçülerini gizle', exact: true })
  assert.equal(await openTurkishGuideButton.getAttribute('aria-expanded'), 'true', 'the keyboard opens the accessible measurement guide')
  await mediumRegion.getByText('Bel çevresi', { exact: true }).waitFor()
  await mediumRegion.getByText('76,5 cm', { exact: true }).waitFor()
  assert.deepEqual(await mediumRegion.locator('.variant-measurements-display dt').allTextContents(), ['Bel çevresi', 'Basen çevresi'])
  await openTurkishGuideButton.focus()
  await customer.keyboard.press('Space')
  assert.equal(await mediumRegion.getByRole('button', { name: 'Beden ölçülerini göster', exact: true }).getAttribute('aria-expanded'), 'false',
    'Space closes the keyboard-operable measurement guide')
  const productPhoto = customer.locator('.detail-photo-gallery .gallery-stage img')
  await productPhoto.evaluate(image => image.decode())
  assert.equal(await productPhoto.evaluate(image => getComputedStyle(image).filter), 'none', 'product photos preserve their supplied colors')

  await customer.getByRole('button', { name: 'English', exact: true }).click()
  await customer.getByRole('heading', { level: 1, name: draft.translations.en.name, exact: true }).waitFor()
  await customer.getByText('Navy', { exact: true }).waitFor()
  await customer.getByText('Cotton denim', { exact: true }).waitFor()
  await customer.getByText('Straight-leg trousers in soft denim.', { exact: true }).waitFor()
  await customer.locator('.measurement-method').getByText(/Measure around your waist/).waitFor()
  const englishGuideButton = mediumRegion.getByRole('button', { name: 'Show size guide', exact: true })
  assert.equal(await englishGuideButton.getAttribute('aria-expanded'), 'false')
  await englishGuideButton.focus()
  await customer.keyboard.press('Enter')
  await mediumRegion.getByText('Waist', { exact: true }).waitFor()
  await mediumRegion.getByText('76.5 cm', { exact: true }).waitFor()
  for (const width of [320, 768, 1440]) {
    await customer.setViewportSize({ width, height: 844 })
    await customer.evaluate(() => new Promise(resolve => requestAnimationFrame(() => resolve())))
    assert.ok(await customer.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
      'product details fit without horizontal overflow at ' + width + 'px')
  }

  const publishedVariants = englishProduct.variants
  const denizSeller = await login('deniz')
  const kiyiSeller = await login('kiyi')
  const socialVariants = {}
  for (const variant of publishedVariants) {
    const offers = {}
    for (const [sellerName, sellerPage] of [['deniz', denizSeller], ['kiyi', kiyiSeller]]) {
      const offerResponse = await sellerPage.request.post('/api/v1/seller/offers', {
        headers,
        data: { variantId: variant.id, terms: { priceMinor: sellerName === 'deniz' ? 76000 : 79000, stock: 8 } },
      })
      assert.equal(offerResponse.status(), 200, `${sellerName} can publish a synthetic offer for ${variant.label}`)
      offers[sellerName] = await offerResponse.json()
    }
    socialVariants[variant.label] = { variantId: variant.id, denizOfferId: offers.deniz, kiyiOfferId: offers.kiyi }
  }
  await writeFile('/teststate/product-details-social.json', JSON.stringify({
    slug, productId: id, variants: socialVariants,
    translations: {
      tr: { ...draft.translations.tr, category: 'Pantolon güncellendi' },
      en: { ...draft.translations.en, category: 'Updated trousers' },
    },
  }), 'utf8')
  await denizSeller.close()
  await kiyiSeller.close()

  console.log('Verified bilingual product details, per-size centimeter measurements, draft preview/publication and responsive storefront:', slug)
} finally {
  await catalogDb.end()
  await browser.close()
}
