import assert from 'node:assert/strict'
import { chromium } from 'playwright'
import { signInPage } from './mfa.mjs'

const baseURL = 'http://storefront'
const slug = process.env.MODA_TEST_SLUG
assert.ok(slug && /^[a-z0-9-]+$/.test(slug), 'Set MODA_TEST_SLUG to a unique run identifier')
const name = 'Linen jacket ' + slug
const turkishName = 'Keten ceket ' + slug
const turkishCategory = 'Giyim'
const routeMatrixOnly = process.argv[2] === 'routes-only'
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })
const headers = { 'X-Moda-Request': '1' }
async function runJourney() {
try {
  const customer = await browser.newPage({ baseURL })
  async function chooseEnglish(page) {
    if (new URL(page.url()).pathname !== '/') await page.goto('/', { waitUntil: 'domcontentloaded' })
    const language = page.getByRole('button', { name: 'English', exact: true })
    if (await language.getAttribute('aria-pressed') !== 'true') await language.click()
    await page.waitForFunction(() => localStorage.getItem('moda.language') === 'en')
    await page.getByRole('heading', { name: 'Product catalog' }).waitFor()
  }
  let ready = false
  for (let attempt = 0; attempt < 30; attempt++) {
    const response = await customer.request.get('/api/v1/products').catch(() => null)
    if (response?.ok()) { ready = true; break }
    await new Promise(resolve => setTimeout(resolve, 1000))
  }
  assert.ok(ready, 'catalog and inventory must both be ready')
  for (const slug of ['canvas-tote', 'cotton-overshirt']) {
    const response = await customer.request.get('/api/catalog/products/' + slug)
    assert.ok(response.ok(), slug + ' starter product is available')
    const product = await response.json()
    const image = product.images?.[0]
    assert.ok(image, slug + ' has a catalog image')
    assert.match(image.url, /[?&]v=2(?:&|$)/, slug + ' image URL invalidates stale browser caches')
  }
  async function verifyStorefrontRoutes() {
    const viewports = [
      { name: 'narrow mobile', width: 320, height: 844, isMobile: true, hasTouch: true },
      { name: 'tablet', width: 768, height: 1024 },
      { name: 'desktop', width: 1440, height: 900 },
    ]
    const routes = [
      ['/', 'Product catalog'],
      ['/products/canvas-tote', 'Canvas Tote'],
      ['/products/cotton-overshirt', 'Cotton Overshirt'],
      ['/sign-in', 'Sign in'],
      ['/register', 'Create a customer account'],
      ['/register/boutique', 'Apply as a boutique'],
      ['/recover', 'Recover your account'],
      ['/verify-email', 'Verify your email'],
      ['/verify-email/resend', 'Resend verification email'],
      ['/reset-password', 'Reset your password'],
      ['/cart', 'Cart'],
      ['/orders/00000000-0000-0000-0000-000000000001', 'Order'],
      ['/admin', 'Admin'],
      ['/seller', 'Seller offers'],
    ]
    const responsiveRoutes = routes.filter(([path]) =>
      ['/', '/products/canvas-tote', '/products/cotton-overshirt', '/sign-in', '/admin', '/seller'].includes(path))
    for (const viewport of viewports) {
      const page = await browser.newPage({
        baseURL,
        viewport: { width: viewport.width, height: viewport.height },
        isMobile: viewport.isMobile,
        hasTouch: viewport.hasTouch,
      })
      const browserEvents = []
      page.on('pageerror', error => browserEvents.push('pageerror: ' + error.message))
      page.on('console', message => {
        if (message.type() === 'error') browserEvents.push('console: ' + message.text())
      })
      page.on('requestfailed', request => browserEvents.push('request failed: ' + request.url()))
      page.on('crash', () => browserEvents.push('page crashed'))
      async function expectRouteHeading(path, heading, visit) {
        try {
          await page.getByRole('heading', { level: 1, name: heading, exact: true }).waitFor()
        } catch (error) {
          const language = await page.evaluate(() => localStorage.getItem('moda.language')).catch(() => null)
          const headings = await page.locator('h1').allTextContents().catch(() => [])
          throw new Error(`${error.message}\nRoute diagnostics: ${JSON.stringify({
            path, viewport: viewport.name, visit, url: page.url(), language, headings,
            browserEvents: browserEvents.slice(-10),
          })}`)
        }
      }
      try {
        await page.addInitScript(() => localStorage.setItem('moda.language', 'en'))
        await page.goto('/', { waitUntil: 'domcontentloaded' })
        await expectRouteHeading('/', 'Product catalog', 0)
        assert.equal(await page.getByRole('button', { name: 'English' }).getAttribute('aria-pressed'), 'true')
        const viewportRoutes = viewport.name === 'desktop' ? routes : responsiveRoutes
        for (const [path, heading] of viewportRoutes) {
          await page.goto(path, { waitUntil: 'domcontentloaded' })
          for (let visit = 0; visit < 2; visit++) {
            if (visit === 1) await page.reload({ waitUntil: 'domcontentloaded' })
            await expectRouteHeading(path, heading, visit)
            if (path === '/' || path.startsWith('/products/')) {
              const photos = page.locator('.product-photo')
              const expectedCount = path === '/' ? 4 : 1
              await photos.nth(expectedCount - 1).waitFor()
              assert.equal(await photos.count(), expectedCount, path + ' photo count at ' + viewport.name)
              for (const photo of await photos.all()) {
                assert.ok(await photo.evaluate(async image => {
                  await image.decode()
                  return image.naturalWidth > 0
                }), path + ' photo loads at ' + viewport.name)
                assert.ok(await photo.evaluate(image => !getComputedStyle(image).filter.includes('grayscale')),
                  path + ' photos preserve their color at ' + viewport.name)
              }
              if (path === '/products/canvas-tote') {
                const purchase = page.locator('.product-purchase')
                await purchase.waitFor()
                assert.equal(await purchase.locator('.product-offer').count(), 1, 'one boutique is shown on the detail page')
                await purchase.getByRole('heading', { name: 'Atelier Deniz', exact: true }).waitFor()
                assert.equal(await page.getByText('Lowest item price', { exact: true }).count(), 0)
                const bounds = await purchase.evaluate(element => {
                  const { left, right, width } = element.getBoundingClientRect()
                  return { left, right, width }
                })
                assert.ok(bounds.left >= 0 && bounds.width > 0 && bounds.right <= viewport.width,
                  'purchase information fits ' + viewport.name)
              }
            }
            assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
              path + ' fits ' + viewport.name + ' (' + viewport.width + 'px)')
          }
        }
      } finally {
        await page.close()
      }
    }
  }
  async function find(page, path = '/') {
    await page.goto(path, { waitUntil: 'domcontentloaded' })
    await page.getByLabel('Search products').fill(name)
    const card = page.locator('article').filter({ has: page.getByRole('heading', { name, exact: true }) }).first()
    await card.waitFor()
    return card
  }
  async function verifyCatalogFilters() {
    const page = customer
    await chooseEnglish(page)
    const search = page.getByLabel('Search products')
    await search.fill(name)
    await search.press('Enter')
    await page.waitForFunction(expected => new URL(location.href).searchParams.get('q') === expected, name)
    const card = page.locator('article').filter({ has: page.getByRole('heading', { name, exact: true }) }).first()
    await card.waitFor()

    await search.fill('no-match-' + slug)
    await page.getByRole('button', { name: 'Search', exact: true }).click()
    await page.getByText('No matching products.', { exact: true }).waitFor()
    await page.goBack()
    assert.equal(await search.inputValue(), name, 'back restores the submitted search')
    await card.waitFor()
    await page.goForward()
    assert.equal(await search.inputValue(), 'no-match-' + slug, 'forward restores the next search')
    await search.fill('')
    await page.waitForFunction(() => !new URL(location.href).searchParams.has('q'))
    await page.goBack()
    assert.equal(await search.inputValue(), 'no-match-' + slug, 'clearing search is reversible')
    await page.goBack()
    assert.equal(await search.inputValue(), name)
    await card.waitFor()

    const filters = page.getByRole('form', { name: 'Filters', exact: true })
    const panel = filters.locator('details')
    const summary = panel.locator('summary')
    const size = filters.getByLabel('Size')
    const inStock = filters.getByLabel('In stock')
    const minimum = filters.getByLabel('Minimum price (TRY)')
    const maximum = filters.getByLabel('Maximum price (TRY)')

    // The disclosure, native select, checkbox, and submit path must all work by keyboard.
    await summary.focus()
    await page.keyboard.press('Enter')
    assert.equal(await size.isVisible(), false, 'the desktop filter panel closes from the keyboard')
    await page.keyboard.press('Enter')
    assert.equal(await size.isVisible(), true, 'the desktop filter panel reopens from the keyboard')
    await page.keyboard.press('Tab')
    assert.equal(await size.evaluate(element => element === document.activeElement), true,
      'the size control follows the disclosure in keyboard order')
    const sizeValues = await size.locator('option').evaluateAll(options => options.map(option => option.value))
    const mediumIndex = sizeValues.indexOf('M')
    assert.ok(mediumIndex > 0, 'the fixture medium size is an available filter option')
    await page.keyboard.press('Home')
    for (let index = 0; index < mediumIndex; index++) await page.keyboard.press('ArrowDown')
    assert.equal(await size.inputValue(), 'M', 'keyboard selection reaches the fixture medium size')
    await page.keyboard.press('Tab')
    assert.equal(await inStock.evaluate(element => element === document.activeElement), true,
      'the availability checkbox follows the size control')
    await page.keyboard.press('Space')
    assert.equal(await inStock.isChecked(), true, 'the availability checkbox toggles from the keyboard')
    await minimum.fill('760')
    await maximum.fill('800')
    await maximum.press('Enter')

    async function waitForFilterParam(key, value) {
      await page.waitForFunction(([parameter, expected]) => new URL(location.href).searchParams.get(parameter) === expected,
        [key, value])
    }
    await waitForFilterParam('size', 'M')
    await waitForFilterParam('inStock', '1')
    await waitForFilterParam('minPrice', '760')
    await waitForFilterParam('maxPrice', '800')
    await filters.getByRole('status').filter({ hasText: '1 boutique listing found' }).waitFor()
    await card.getByText('Kıyı Studio', { exact: true }).waitFor()
    const matchingPrice = new Intl.NumberFormat('tr-TR', { style: 'currency', currency: 'TRY' }).format(795)
    assert.equal(await card.locator('.summary strong').textContent(), matchingPrice,
      'size, stock, and price filters keep the matching Kıyı offer together')

    const sharedFilterSearch = new URL(page.url()).search
    await page.reload({ waitUntil: 'domcontentloaded' })
    assert.equal(await page.getByLabel('Search products').inputValue(), name, 'a shared URL restores the search')
    await page.locator('article').filter({ has: page.getByRole('heading', { name, exact: true }) }).waitFor()
    assert.equal(await page.getByLabel('Size').inputValue(), 'M', 'a shared URL restores the selected size')
    assert.equal(await page.getByLabel('In stock').isChecked(), true, 'a shared URL restores availability')
    assert.equal(await page.getByLabel('Minimum price (TRY)').inputValue(), '760')
    assert.equal(await page.getByLabel('Maximum price (TRY)').inputValue(), '800')
    assert.equal(new URL(page.url()).search, sharedFilterSearch, 'reloading preserves the shareable filter URL')

    await page.getByLabel('Minimum price (TRY)').fill('720')
    await page.getByLabel('Maximum price (TRY)').fill('740')
    await page.getByRole('button', { name: 'Apply filters', exact: true }).click()
    await waitForFilterParam('maxPrice', '740')
    await page.getByText('No matching products.', { exact: true }).waitFor()
    await page.goBack()
    await waitForFilterParam('maxPrice', '800')
    await page.locator('article').filter({ has: page.getByRole('heading', { name, exact: true }) }).waitFor()
    await page.goForward()
    await waitForFilterParam('maxPrice', '740')
    await page.getByText('No matching products.', { exact: true }).waitFor()
    await page.getByRole('button', { name: 'Clear filters', exact: true }).click()
    await page.waitForFunction(() => ['size', 'inStock', 'minPrice', 'maxPrice'].every(key =>
      !new URL(location.href).searchParams.has(key)))
    const listings = page.locator('article').filter({ has: page.getByRole('heading', { name, exact: true }) })
    await listings.getByText('Atelier Deniz', { exact: true }).waitFor()
    await listings.getByText('Kıyı Studio', { exact: true }).waitFor()
    assert.equal(await listings.count(), 2, 'each boutique has its own catalog listing')
    await filters.getByRole('status').filter({ hasText: '2 boutique listings found' }).waitFor()

    await page.getByRole('button', { name: 'Türkçe', exact: true }).click()
    await page.getByLabel('Ürün ara').fill(turkishName)
    await page.getByLabel('Ürün ara').press('Enter')
    await page.waitForFunction(expected => new URL(location.href).searchParams.get('q') === expected, turkishName)
    const turkishCard = page.locator('article').filter({ has: page.getByRole('heading', { name: turkishName, exact: true }) }).first()
    await turkishCard.waitFor()
    const turkishFilters = page.getByRole('form', { name: 'Filtreler', exact: true })
    await turkishFilters.getByLabel('Beden').selectOption('M')
    await turkishFilters.getByLabel('Stokta olanlar').check()
    await turkishFilters.getByLabel('En düşük fiyat (TRY)').fill('900')
    await turkishFilters.getByLabel('En yüksek fiyat (TRY)').fill('950')
    await turkishFilters.getByRole('button', { name: 'Filtreleri uygula', exact: true }).click()
    await turkishFilters.getByRole('status').filter({ hasText: '0 butik ilanı bulundu' }).waitFor()
    await page.getByText('Eşleşen ürün bulunamadı.', { exact: true }).waitFor()
    await turkishFilters.getByRole('button', { name: 'Filtreleri temizle', exact: true }).click()
    await turkishCard.waitFor()

    const mobile = await browser.newPage({
      baseURL,
      viewport: { width: 320, height: 844 },
      isMobile: true,
      hasTouch: true,
    })
    try {
      await mobile.addInitScript(() => localStorage.setItem('moda.language', 'en'))
      await mobile.goto('/?size=M&inStock=1&minPrice=760&maxPrice=800', { waitUntil: 'domcontentloaded' })
      await mobile.getByRole('heading', { name: 'Product catalog' }).waitFor()
      const mobilePanel = mobile.locator('.catalog-filter-panel')
      const mobileSummary = mobilePanel.locator('summary')
      await mobileSummary.waitFor()
      assert.equal(await mobilePanel.getByLabel('Size').isVisible(), false,
        'the filter controls collapse into a mobile panel')
      await mobileSummary.tap()
      assert.equal(await mobilePanel.getByLabel('Size').inputValue(), 'M',
        'mobile visitors can open filters restored from the URL')
      assert.equal(await mobilePanel.getByLabel('In stock').isChecked(), true)
      const bounds = await mobilePanel.evaluate(element => {
        const { left, right } = element.getBoundingClientRect()
        return { left, right, viewport: window.innerWidth }
      })
      assert.ok(bounds.left >= 0 && bounds.right <= bounds.viewport,
        'the opened mobile filter panel fits a 320px viewport')
      assert.ok(await mobile.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
        'the mobile filters do not cause horizontal scrolling')
    } finally {
      await mobile.close()
    }
  }
  async function verifyCatalogLanguages() {
    const page = customer
      await page.goto('/', { waitUntil: 'domcontentloaded' })
      await page.getByRole('button', { name: 'Türkçe', pressed: true }).waitFor()
      await chooseEnglish(page)
      await page.getByLabel('Search products').fill(turkishName)
      const card = page.locator('article').filter({ has: page.getByRole('heading', { name, exact: true }) }).first()
      await card.getByText('Clothing', { exact: true }).waitFor()

      await page.getByRole('button', { name: 'Türkçe' }).click()
      await page.getByRole('heading', { name: turkishName, exact: true }).first().waitFor()
      await page.locator('article').filter({ has: page.getByRole('heading', { name: turkishName, exact: true }) })
        .first().locator('a.card-link').click()
      await page.getByRole('heading', { level: 1, name: turkishName, exact: true }).waitFor()
      await page.getByText(turkishCategory, { exact: true }).waitFor()
      await page.getByRole('heading', { name: 'Satıcı butik', exact: true }).waitFor()
      await page.getByRole('radio', { name: 'M', exact: true }).click()
      const turkishOffers = page.getByRole('region', { name: 'M', exact: true })
      try {
        await turkishOffers.getByText('Fiyat', { exact: true }).first().waitFor()
      } catch (error) {
        const diagnostic = {
          url: page.url(),
          documentLanguage: await page.locator('html').getAttribute('lang'),
          selectedLanguage: await page.getByRole('button', { name: 'Türkçe', exact: true }).getAttribute('aria-pressed'),
          selectedSize: await page.getByRole('radio').evaluateAll(radios => radios.filter(radio => radio.checked).map(radio => radio.value)),
          offerRegion: await turkishOffers.innerText().catch(() => 'M variant region unavailable'),
          visiblePageText: await page.locator('body').innerText().catch(() => 'page text unavailable'),
        }
        throw new Error(`${error instanceof Error ? error.message : error}\nTurkish product detail diagnostics: ${JSON.stringify(diagnostic)}`)
      }
      await turkishOffers.getByText('Stok', { exact: true }).first().waitFor()

      const response = await page.request.get('/api/v1/products', { params: { q: name, lang: 'tr' } })
      assert.equal(response.status(), 200)
      const { items } = await response.json()
      assert.deepEqual(items.map(({ slug: itemSlug, name: itemName, category }) => [itemSlug, itemName, category]),
        [[slug, turkishName, turkishCategory]])

      for (const lang of ['tr', 'en']) {
        const legacy = await page.request.get('/api/catalog/products/' + slug + '-legacy', { params: { lang } })
        assert.equal(legacy.status(), 200)
        const { name: legacyName, category: legacyCategory } = await legacy.json()
        assert.equal(legacyName, 'Legacy ' + slug)
        assert.equal(legacyCategory, 'Accessories')
      }

      const missingEnglishName = turkishName + ' only'
      await chooseEnglish(page)
      await page.getByLabel('Search products').fill(missingEnglishName)
      const fallbackCard = page.locator('article').filter({ has: page.getByRole('heading', { name: missingEnglishName, exact: true }) })
      await fallbackCard.getByText(turkishCategory, { exact: true }).waitFor()
      const fallbackSearch = await page.request.get('/api/v1/products', {
        params: { q: missingEnglishName, lang: 'en' },
      })
      assert.equal(fallbackSearch.status(), 200)
      const { items: fallbackItems } = await fallbackSearch.json()
      assert.deepEqual(fallbackItems.map(({ slug: itemSlug, name: itemName, category }) => [itemSlug, itemName, category]),
        [[slug + '-missing-en', missingEnglishName, turkishCategory]])
  }
  async function login(account) {
    const page = await browser.newPage({ baseURL })
    await signInPage(page, account, process.env['MODA_' + account.toUpperCase() + '_PASSWORD'] || account + '-local')
    return page
  }
  async function saveOffer(page, amount, stock, button, variant = 'M') {
    await page.goto('/seller', { waitUntil: 'domcontentloaded' })
    const offerView = button === 'Add offer' ? 'Find products' : 'My offers'
    await page.getByRole('button', { name: offerView }).click()
    const editor = page.locator('article').filter({ has: page.getByRole('heading', { name, exact: true }) }).getByRole('form', { name: 'Edit offer for ' + variant, exact: true })
    await editor.getByLabel('Price (TRY)').fill(amount)
    await editor.getByLabel('Stock').fill(stock)
    const response = page.waitForResponse(r => r.url().includes('/seller/offers') && r.request().method() !== 'GET')
    await editor.getByRole('button', { name: button }).click()
    assert.ok((await response).ok())
  }
  if (process.argv[2] === 'telemetry-fixture') {
    const admin = await login('admin')
    const seller = await login('deniz')
    try {
      const response = await admin.request.post('/api/v1/admin/products', { headers, data: {
        slug, name, category: 'Clothing', sizes: ['M'], reason: 'Create synthetic telemetry worker fixture',
      } })
      assert.equal(response.status(), 201, 'create the synthetic telemetry product')
      await saveOffer(seller, '750', '3', 'Add offer')
    } finally {
      await admin.close()
      await seller.close()
    }
    return
  }
  if (routeMatrixOnly) {
    await verifyStorefrontRoutes()
    console.log('Verified storefront route matrix:', process.argv[2])
    return
  }
  if (process.argv[2] !== 'verify-restart') {
    await verifyStorefrontRoutes()
    const admin = await login('admin')
    await admin.getByLabel('Product name (Turkish)').fill(turkishName)
    await admin.getByLabel('Category (Turkish)').fill(turkishCategory)
    await admin.getByLabel('Product name (English)').fill(name)
    await admin.getByLabel('Category (English)').fill('Clothing')
    await admin.getByLabel('URL slug').fill(slug)
    await admin.getByLabel('Sizes, separated by commas').fill('M, L')
    await admin.getByLabel('Change reason').fill('Create the bilingual catalog journey fixture')
    const publication = admin.waitForResponse(r => r.url().endsWith('/admin/products') && r.request().method() === 'POST')
    await admin.getByRole('button', { name: 'Publish', exact: true }).click()
    assert.equal((await publication).status(), 201)
    const legacy = await admin.request.post('/api/v1/admin/products', { headers, data: {
      slug: slug + '-legacy', name: 'Legacy ' + slug, category: 'Accessories', sizes: ['One size'],
      reason: 'Create the legacy catalog fixture',
    } })
    assert.equal(legacy.status(), 201)
    const missingEnglish = await admin.request.post('/api/v1/admin/products', { headers, data: {
      slug: slug + '-missing-en', translations: { tr: { name: turkishName + ' only', category: turkishCategory } },
      sizes: ['One size'], reason: 'Create the Turkish-only catalog fixture',
    } })
    assert.equal(missingEnglish.status(), 201)
    const first = await login('deniz')
    const second = await login('kiyi')
    const fallbackProduct = await (await first.request.get('/api/catalog/products/' + slug + '-missing-en')).json()
    const fallbackOffer = await first.request.post('/api/v1/seller/offers', {
      headers, data: { variantId: fallbackProduct.variants[0].id, terms: { priceMinor: 10000, stock: 3 } },
    })
    assert.equal(fallbackOffer.status(), 200, 'a boutique lists the Turkish-only product')
    await saveOffer(first, '750', '8', 'Add offer')
    await saveOffer(second, '795', '4', 'Add offer')
    await saveOffer(first, '820', '2', 'Add offer', 'L')
    const product = await (await customer.request.get('/api/catalog/products/' + slug)).json()
    const original = product.variants.find(v => v.label === 'M').offers.find(o => o.sellerId === 'deniz')
    const update = { terms: { priceMinor: 100, stock: 90 }, version: original.version }
    const path = '/api/v1/seller/offers/' + original.id
    assert.equal((await second.request.put(path, { headers, data: update })).status(), 409)
    assert.equal((await customer.request.put(path, { headers, data: update })).status(), 401)
    assert.equal((await second.request.post('/api/v1/admin/products', { headers, data: {} })).status(), 403)
    const concurrentUpdates = [
      { terms: { priceMinor: 76000, stock: 6 }, version: original.version },
      { terms: { priceMinor: 77000, stock: 7 }, version: original.version },
    ]
    const concurrentResponses = await Promise.all(concurrentUpdates.map(change =>
      first.request.put(path, { headers, data: change })))
    const concurrentStatuses = concurrentResponses.map(response => response.status())
    assert.equal(concurrentStatuses.filter(status => status === 204).length, 1, 'one same-owner edit succeeds')
    assert.equal(concurrentStatuses.filter(status => status === 409).length, 1, 'the stale same-owner edit is rejected')
    const winningUpdate = concurrentUpdates[concurrentStatuses.indexOf(204)]
    const afterConcurrentUpdate = await (await customer.request.get('/api/catalog/products/' + slug)).json()
    const persistedWinner = afterConcurrentUpdate.variants.find(v => v.label === 'M').offers.find(o => o.id === original.id)
    assert.deepEqual(
      { priceMinor: persistedWinner.priceMinor, stock: persistedWinner.stock, version: persistedWinner.version },
      { ...winningUpdate.terms, version: original.version + 1 },
      'persisted offer matches the successful concurrent update',
    )
    await saveOffer(first, '750', '3', 'Update offer')
    assert.equal((await first.request.put(path, { headers, data: update })).status(), 409)
  }
  await verifyCatalogLanguages()
  await verifyCatalogFilters()
  await chooseEnglish(customer)
  const card = await find(customer)
  await card.locator('a.card-link').click()
  const mediumSize = customer.getByRole('radio', { name: 'M', exact: true })
  await mediumSize.focus()
  const largeSize = customer.getByRole('radio', { name: 'L', exact: true })
  await customer.keyboard.press('ArrowLeft')
  assert.equal(await largeSize.isChecked(), true, 'arrow keys select the next size')
  await customer.getByRole('heading', { name: 'L', exact: true }).waitFor()
  const large = customer.getByRole('region', { name: 'L', exact: true })
  const largeRow = large.locator('.product-offer')
  assert.equal(await largeRow.count(), 1, 'the selected boutique has one purchase panel')
  await largeRow.getByText('Atelier Deniz', { exact: true }).waitFor()
  await largeRow.getByText(new Intl.NumberFormat('tr-TR', { style: 'currency', currency: 'TRY' }).format(820), { exact: true }).waitFor()
  await customer.keyboard.press('ArrowRight')
  assert.equal(await mediumSize.isChecked(), true, 'arrow keys return to the prior size')
  const medium = customer.getByRole('region', { name: 'M', exact: true })
  await medium.getByText('Atelier Deniz', { exact: true }).waitFor()
  assert.equal(await medium.getByText('Kıyı Studio', { exact: true }).count(), 0)
  await customer.goto('/products/' + slug + '?seller=kiyi')
  await customer.getByRole('radio', { name: 'M', exact: true }).click()
  const kiyi = customer.getByRole('region', { name: 'M', exact: true })
  await kiyi.getByText('Kıyı Studio', { exact: true }).waitFor()
  await kiyi.getByText(new Intl.NumberFormat('tr-TR', { style: 'currency', currency: 'TRY' }).format(795), { exact: true }).waitFor()
  await kiyi.getByText('4 available', { exact: true }).waitFor()
  await customer.goto('/products/' + slug + '?seller=deniz')
  await customer.getByRole('radio', { name: 'M', exact: true }).click()
  await customer.getByRole('region', { name: 'M', exact: true }).getByText('3 available', { exact: true }).waitFor()
  if (process.argv[2] !== 'verify-restart') {
    const denizSeller = await login('deniz')
    const kiyiSeller = await login('kiyi')
    try {
      await saveOffer(denizSeller, '750', '0', 'Update offer')
      await saveOffer(kiyiSeller, '795', '0', 'Update offer')
      await customer.reload({ waitUntil: 'domcontentloaded' })
      const mediumAfterReload = customer.getByRole('radio', { name: 'M', exact: true })
      await mediumAfterReload.click()
      assert.equal(await mediumAfterReload.isChecked(), true, 'M is selected again after reloading the product page')
      const soldOut = customer.getByRole('region', { name: 'M', exact: true })
      await soldOut.getByRole('status').filter({ hasText: 'Out of stock' }).waitFor()
      assert.equal(await soldOut.getByRole('button', { name: 'Add to cart', exact: true }).count(), 0,
        'anonymous visitors see availability but cannot add offers to cart')
      const soldOutStockLabels = soldOut.getByText('Out of stock', { exact: true })
      assert.equal(await soldOutStockLabels.count(), 2)
      for (const stock of await soldOutStockLabels.all()) await stock.waitFor()
    } finally {
      await saveOffer(denizSeller, '750', '3', 'Update offer')
      await saveOffer(kiyiSeller, '795', '4', 'Update offer')
      await denizSeller.close()
      await kiyiSeller.close()
    }
  }
  console.log('Verified boutique catalog journey:', slug, process.argv[2] || 'write and compare')
} finally {
  await browser.close()
}
}

await runJourney()
