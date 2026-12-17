import assert from 'node:assert/strict'
import { randomUUID } from 'node:crypto'
import { readFile } from 'node:fs/promises'
import { chromium } from 'playwright'
import { Pool } from 'pg'
import { signInPage } from './mfa.mjs'

const headers = { 'X-Moda-Request': '1' }
const password = 'Local-favorites-password-1!'
const run = randomUUID().slice(0, 8)
const slug = process.env.MODA_TEST_SLUG
assert.ok(slug)
const db = new Pool({
  host: 'engagement-db', database: 'engagement', user: 'engagement', password: process.env.ENGAGEMENT_TEST_DB_PASSWORD,
})
const pagingCustomer = 'favorites-pagination-' + run
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })

async function createCustomer(label) {
  const page = await browser.newPage({ baseURL: 'http://storefront', viewport: { width: 390, height: 844 } })
  await page.goto('/sign-in')
  await page.getByRole('button', { name: 'English', exact: true }).click()
  await page.getByRole('link', { name: 'Create a customer account', exact: true }).click()
  const email = `favorites-${label}-${run}@example.test`
  await page.getByLabel('Display name').fill('Favorites fixture ' + label)
  await page.getByLabel('Email', { exact: true }).fill(email)
  await page.getByLabel('New password').fill(password)
  await page.getByRole('button', { name: 'Create account', exact: true }).click()
  await page.getByText('Check your email to verify your account.').waitFor()
  let verification
  for (let attempt = 0; attempt < 30 && !verification; attempt++) {
    const response = await fetch('http://mailpit:8025/api/v1/message/latest')
    if (response.ok) {
      const message = await response.json()
      if (message.To?.some(recipient => recipient.Address === email)) verification = message.Text?.match(/https?:\/\/[^\s<>]+/)?.[0]
    }
    if (!verification) await new Promise(resolve => setTimeout(resolve, 500))
  }
  assert.ok(verification, 'Verification email was delivered')
  const url = new URL(verification)
  await page.goto(url.pathname + url.search)
  await page.getByRole('button', { name: 'Verify email', exact: true }).click()
  await page.getByText('Email verified. You can now sign in.').waitFor()
  await signInPage(page, email, password)
  return page
}

try {
  const first = await createCustomer('first')
  const second = await createCustomer('second')
  const productResponse = await first.request.get('/api/catalog/products/' + slug + '?lang=en')
  assert.equal(productResponse.status(), 200)
  const product = await productResponse.json()
  const path = '/api/v1/me/favorites/' + product.id
  const anonymous = await fetch('http://storefront' + path)
  assert.equal(anonymous.status, 401)
  assert.equal((await first.request.put(path)).status(), 403, 'mutation requires request marker')
  assert.equal((await first.request.put('/api/v1/me/favorites/' + randomUUID(), { headers })).status(), 404)
  await first.goto('/products/' + slug)
  const add = first.getByRole('button', { name: 'Add to favorites', exact: true })
  await add.click()
  await first.getByRole('button', { name: 'Remove from favorites', exact: true }).waitFor()
  assert.equal((await first.request.put(path, { headers })).status(), 204, 'repeat save is idempotent')
  assert.deepEqual(await (await second.request.get(path)).json(), { saved: false }, 'customers are isolated')
  assert.equal((await second.request.delete(path, { headers })).status(), 204)
  assert.deepEqual(await (await first.request.get(path)).json(), { saved: true })
  await first.getByRole('link', { name: 'Favorites', exact: true }).click()
  await first.getByRole('link', { name: product.name, exact: true }).waitFor()
  for (const width of [320, 768, 1440]) {
    await first.setViewportSize({ width, height: 900 })
    assert.ok(await first.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
      'Favorites fits the viewport')
    await first.getByRole('button', { name: 'Remove from favorites', exact: true }).waitFor()
  }
  await first.getByRole('button', { name: 'Remove from favorites', exact: true }).click()
  await first.getByText('No favorites yet.', { exact: true }).waitFor()
  assert.equal((await first.request.delete(path, { headers })).status(), 204, 'repeat removal is idempotent')
  assert.deepEqual(await (await first.request.get(path)).json(), { saved: false })

  const internalBase = 'http://engagement:8080/internal/v1/customers/' + pagingCustomer + '/favorites'
  assert.equal((await fetch(internalBase)).status, 401, 'internal routes require a service key')
  await db.query(`INSERT INTO customer_favorites(customer_id,product_id)
    SELECT $1,gen_random_uuid() FROM generate_series(1,101)`, [pagingCustomer])
  const internalHeaders = { 'X-Service-Key': process.env.ENGAGEMENT_KEY }
  const firstPage = await (await fetch(internalBase, { headers: internalHeaders })).json()
  assert.equal(firstPage.productIds.length, 100)
  assert.ok(firstPage.nextCursor)
  const lastPage = await (await fetch(internalBase + '?cursor=' + firstPage.nextCursor, { headers: internalHeaders })).json()
  assert.equal(lastPage.productIds.length, 1)
  assert.equal(lastPage.nextCursor, null)
  assert.equal(new Set([...firstPage.productIds, ...lastPage.productIds]).size, 101)

  // Seed a synthetic internal record for the isolated backup/restore rehearsal.
  const fixture = JSON.parse(await readFile('/teststate/product-details-social.json', 'utf8'))
  const internal = 'http://engagement:8080/internal/v1/customers/backup-restore-favorites/favorites/' + fixture.productId
  const seeded = await fetch(internal, { method: 'PUT', headers: { ...headers, 'X-Service-Key': process.env.ENGAGEMENT_KEY } })
  assert.equal(seeded.status, 204)
  console.log('Customer favorites, isolation, idempotency and responsive views verified.')
} finally {
  await browser.close()
  try {
    await db.query('DELETE FROM customer_favorites WHERE customer_id=$1', [pagingCustomer])
  } finally { await db.end() }
}
