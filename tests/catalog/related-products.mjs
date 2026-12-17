import assert from 'node:assert/strict'
import { randomUUID } from 'node:crypto'
import { chromium } from 'playwright'
import { Pool } from 'pg'

const db = new Pool({ host: 'db', database: 'moda', user: 'moda', password: process.env.CATALOG_TEST_DB_PASSWORD })
const browser = await chromium.launch({ args: ['--disable-dev-shm-usage'] })
const run = randomUUID().slice(0, 8)
const categories = []
const products = []

async function category(label) {
  const result = await db.query('INSERT INTO catalog_categories(category_key) VALUES($1) RETURNING id', ['related-' + run + '-' + label])
  categories.push(result.rows[0].id)
  return result.rows[0].id
}

async function product(categoryId, label, status = 'published', active = true, english = true) {
  const slug = 'related-' + run + '-' + label
  const result = await db.query(`
    INSERT INTO products(slug,name,category,status,category_id) VALUES($1,$2,$3,$4,$5) RETURNING id
  `, [slug, 'Fallback ' + label, 'Test category', status, categoryId])
  const id = result.rows[0].id
  products.push(id)
  await db.query('INSERT INTO variants(product_id,label,active) VALUES($1,$2,$3)', [id, 'M', active])
  await db.query('INSERT INTO product_translations(product_id,language,name,category) VALUES($1,$2,$3,$4)',
    [id, 'tr', 'Türkçe ' + label, 'Test kategorisi'])
  if (english) await db.query('INSERT INTO product_translations(product_id,language,name,category) VALUES($1,$2,$3,$4)',
    [id, 'en', 'English ' + label, 'Test category'])
  return { id, slug, label }
}

async function related(id, language) {
  return fetch('http://storefront/api/v1/products/' + id + '/related?lang=' + language)
}

try {
  const same = await category('same')
  const other = await category('other')
  const source = await product(same, 'source')
  const published = []
  for (let index = 0; index < 10; index++) {
    published.push(await product(same, String(index).padStart(2, '0'), 'published', true, index !== 0))
  }
  const draft = await product(same, 'draft', 'draft')
  await product(same, 'archived', 'archived')
  await product(same, 'inactive', 'published', false)
  const solo = await product(other, 'solo')

  const response = await related(source.id, 'en')
  assert.equal(response.status, 200)
  const { items } = await response.json()
  assert.deepEqual(items.map(item => item.id), published.slice(0, 8).map(item => item.id), 'bounded stable order and publication filtering')
  assert.equal(items[0].name, 'Türkçe 00', 'missing English falls back to Turkish')
  assert.equal(items[1].name, 'English 01')
  assert.deepEqual((await (await related(source.id, 'tr')).json()).items.map(item => item.name),
    published.slice(0, 8).map(item => 'Türkçe ' + item.label))
  assert.equal((await related(draft.id, 'en')).status, 404)
  assert.equal((await related(randomUUID(), 'en')).status, 404)
  assert.equal((await related(source.id, 'invalid')).status, 400)
  assert.deepEqual(await (await related(solo.id, 'en')).json(), { items: [] })

  const page = await browser.newPage({ baseURL: 'http://storefront' })
  await page.addInitScript(() => localStorage.setItem('moda.language', 'en'))
  await page.goto('/products/' + source.slug)
  const section = page.getByRole('region', { name: 'More in this category' })
  await section.waitFor()
  assert.equal(await section.getByRole('link').count(), 8)
  for (const width of [390, 768, 1440]) {
    await page.setViewportSize({ width, height: 900 })
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), 'Related products fit viewport')
  }
  await section.getByRole('link', { name: 'English 01', exact: true }).click()
  await page.waitForURL('**/products/' + published[1].slug)
  await page.getByRole('heading', { name: 'English 01', exact: true }).waitFor()
  await page.getByRole('button', { name: 'Türkçe', exact: true }).click()
  await page.getByRole('heading', { name: 'Bu kategorideki diğer ürünler' }).waitFor()
  console.log('Related product filtering, ordering, localization and responsive navigation verified.')
} finally {
  await browser.close()
  if (products.length) {
    await db.query('DELETE FROM variants WHERE product_id=ANY($1::uuid[])', [products])
    await db.query('DELETE FROM products WHERE id=ANY($1::uuid[])', [products])
  }
  if (categories.length) await db.query('DELETE FROM catalog_categories WHERE id=ANY($1::uuid[])', [categories])
  await db.end()
}
