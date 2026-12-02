import assert from 'node:assert/strict'
import { chromium } from 'playwright'

const baseURL = 'http://storefront'
const slug = process.env.MODA_TEST_SLUG
assert.ok(slug && /^[a-z0-9-]+$/.test(slug), 'Set MODA_TEST_SLUG to a unique run identifier')
const name = 'Linen jacket ' + slug
const browser = await chromium.launch()
const headers = { 'X-Moda-Request': '1' }
try {
  const customer = await browser.newPage({ baseURL })
  async function chooseEnglish(page) {
    await page.goto('/')
    await page.getByRole('heading', { name: 'Ürün kataloğu' }).waitFor()
    await page.getByRole('button', { name: 'English' }).click()
    await page.getByRole('heading', { name: 'Product catalog' }).waitFor()
  }
  let ready = false
  for (let attempt = 0; attempt < 30; attempt++) {
    const response = await customer.request.get('/api/v1/products').catch(() => null)
    if (response?.ok()) { ready = true; break }
    await new Promise(resolve => setTimeout(resolve, 1000))
  }
  assert.ok(ready, 'catalog and inventory must both be ready')
  async function verifyStorefrontRoutes() {
    const mobile = await browser.newPage({ baseURL, viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true })
    try {
      await chooseEnglish(mobile)
      const routes = [
        ['/', 'Product catalog'],
        ['/products/canvas-tote', 'Canvas Tote'],
        ['/sign-in', 'Staff sign in'],
        ['/admin', 'Admin'],
        ['/seller', 'Seller offers'],
      ]
      for (const [path, heading] of routes) {
        await mobile.goto(path)
        for (let visit = 0; visit < 2; visit++) {
          if (visit === 1) await mobile.reload()
          await mobile.getByRole('heading', { level: 1, name: heading, exact: true }).waitFor()
          if (path === '/' || path.startsWith('/products/')) {
            const photos = mobile.locator('.product-photo')
            const expectedCount = path === '/' ? 3 : 1
            await photos.nth(expectedCount - 1).waitFor()
            assert.equal(await photos.count(), expectedCount)
            for (const photo of await photos.all()) {
              assert.ok(await photo.evaluate(async image => {
                await image.decode()
                return image.naturalWidth > 0
              }))
            }
          }
          assert.ok(await mobile.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), path + ' fits the mobile viewport')
        }
      }
    } finally {
      await mobile.close()
    }
  }
  async function find(page, path = '/') {
    await page.goto(path)
    await page.getByLabel('Search products').fill(name)
    const card = page.locator('article').filter({ has: page.getByRole('heading', { name, exact: true }) })
    await card.waitFor()
    return card
  }
  async function login(account) {
    const page = await browser.newPage({ baseURL })
    await chooseEnglish(page)
    await page.getByRole('link', { name: 'Staff sign in' }).click()
    await page.getByLabel('Account', { exact: true }).fill(account)
    await page.getByLabel('Password').fill(process.env['MODA_' + account.toUpperCase() + '_PASSWORD'] || account + '-local')
    await page.getByRole('button', { name: 'Sign in', exact: true }).click()
    await page.getByRole('button', { name: 'Sign out' }).waitFor()
    return page
  }
  async function saveOffer(page, amount, stock, button) {
    await page.goto('/seller')
    await page.getByRole('button', { name: button === 'Add offer' ? 'Find products' : 'My offers' }).click()
    await page.getByLabel('Search products').fill(name)
    const editor = page.locator('article').filter({ has: page.getByRole('heading', { name, exact: true }) }).getByRole('form', { name: 'Edit offer for M', exact: true })
    await editor.getByLabel('Price (TRY)').fill(amount)
    await editor.getByLabel('Stock').fill(stock)
    const response = page.waitForResponse(r => r.url().includes('/seller/offers') && r.request().method() !== 'GET')
    await editor.getByRole('button', { name: button }).click()
    assert.ok((await response).ok())
  }
  if (process.argv[2] !== 'verify-restart') {
    await verifyStorefrontRoutes()
    const admin = await login('admin')
    await admin.getByLabel('Product name').fill(name)
    await admin.getByLabel('URL slug').fill(slug)
    await admin.getByLabel('Category').fill('Clothing')
    await admin.getByLabel('Sizes, separated by commas').fill('M, L')
    const publication = admin.waitForResponse(r => r.url().endsWith('/admin/products'))
    await admin.getByRole('button', { name: 'Publish', exact: true }).click()
    assert.equal((await publication).status(), 201)
    const first = await login('deniz')
    const second = await login('kiyi')
    await saveOffer(first, '750', '8', 'Add offer')
    await saveOffer(second, '795', '4', 'Add offer')
    const product = await (await customer.request.get('/api/catalog/products/' + slug)).json()
    const original = product.variants.find(v => v.label === 'M').offers.find(o => o.sellerId === 'deniz')
    const update = { terms: { priceMinor: 100, stock: 90 }, version: original.version }
    const path = '/api/v1/seller/offers/' + original.id
    assert.equal((await second.request.put(path, { headers, data: update })).status(), 409)
    assert.equal((await customer.request.put(path, { headers, data: update })).status(), 401)
    assert.equal((await second.request.post('/api/v1/admin/products', { headers, data: {} })).status(), 403)
    await saveOffer(first, '750', '3', 'Update offer')
    assert.equal((await first.request.put(path, { headers, data: update })).status(), 409)
  }
  await chooseEnglish(customer)
  const card = await find(customer)
  await card.getByRole('link', { name, exact: true }).click()
  await customer.getByRole('button', { name: 'L', exact: true }).click()
  await customer.getByRole('heading', { name: 'L', exact: true }).waitFor()
  await customer.getByRole('button', { name: 'M', exact: true }).click()
  const medium = customer.getByRole('region', { name: 'M', exact: true })
  const rows = medium.getByRole('listitem')
  assert.equal(await rows.count(), 2)
  for (const [seller, amount, stock] of [['Atelier Deniz', 750, 3], ['Kıyı Studio', 795, 4]]) {
    const row = rows.filter({ hasText: seller })
    await row.getByText(new Intl.NumberFormat('tr-TR', { style: 'currency', currency: 'TRY' }).format(amount), { exact: true }).waitFor()
    await row.getByText(stock + ' available', { exact: true }).waitFor()
  }
  console.log('Verified boutique catalog journey:', slug, process.argv[2] || 'write and compare')
} finally {
  await browser.close()
}
