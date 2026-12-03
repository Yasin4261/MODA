import assert from 'node:assert/strict'
import { randomUUID } from 'node:crypto'
import { request } from 'playwright'

const slug = process.env.MODA_TEST_SLUG
assert.ok(slug, 'Set MODA_TEST_SLUG to the catalog journey fixture')
const storefront = 'http://storefront'
const inventory = 'http://inventory:8080/internal/v1/'
const headers = { 'Content-Type': 'application/json', 'X-Service-Key': process.env.INVENTORY_KEY }

async function readOffer() {
  const response = await fetch(storefront + '/api/catalog/products/' + slug)
  assert.equal(response.status, 200)
  const product = await response.json()
  return product.variants.find(variant => variant.label === 'M').offers.find(offer => offer.sellerId === 'deniz')
}

async function reserve(command) {
  const response = await fetch(inventory + 'reservations', { method: 'POST', headers, body: JSON.stringify(command) })
  return { status: response.status, result: await response.json() }
}

const offer = await readOffer()
assert.ok(offer.stock > 0)
assert.equal(offer.onHand, undefined)
const seller = await request.newContext({ baseURL: storefront, extraHTTPHeaders: { 'X-Moda-Request': '1' } })
assert.equal((await seller.post('/api/v1/session', {
  data: { account: 'deniz', password: process.env.MODA_DENIZ_PASSWORD || 'deniz-local' },
})).status(), 200)
const commands = Array.from({ length: 2 }, () => ({
  orderId: randomUUID(),
  lines: [{ orderItemId: randomUUID(), offerId: offer.id, quantity: offer.stock, expectedUnitPriceMinor: offer.priceMinor, currency: 'TRY' }],
}))
const responses = await Promise.all(commands.map(reserve))
assert.deepEqual(responses.map(response => response.status).sort(), [200, 409])
const winnerIndex = responses.findIndex(response => response.status === 200)
const winner = responses[winnerIndex].result
const loser = responses[1 - winnerIndex].result
assert.equal(winner.status, 'active')
assert.equal(loser.code, 'insufficient_stock')

const replay = await reserve(commands[winnerIndex])
assert.equal(replay.status, 200)
assert.equal(replay.result.reservationId, winner.reservationId)
assert.equal((await readOffer()).stock, 0)
const sellerResponse = await seller.get('/api/v1/seller/products', { params: { q: slug } })
assert.equal(sellerResponse.status(), 200)
const sellerCatalog = await sellerResponse.json()
const sellerOffers = sellerCatalog.items.find(product => product.slug === slug).variants.flatMap(variant => variant.offers)
assert.equal(sellerOffers.find(item => item.id === offer.id).onHand, offer.stock)
assert.ok(sellerOffers.filter(item => item.sellerId !== 'deniz').every(item => item.onHand === undefined))
assert.equal((await seller.put('/api/v1/seller/offers/' + offer.id, {
  data: { version: offer.version, terms: { priceMinor: offer.priceMinor, stock: 0 } },
})).status(), 409)
await seller.dispose()
const altered = structuredClone(commands[winnerIndex])
altered.lines[0].expectedUnitPriceMinor++
const conflict = await reserve(altered)
assert.equal(conflict.status, 409)
assert.equal(conflict.result.code, 'idempotency_key_reused')

const remaining = new Date(winner.expiresAt).getTime() - Date.now()
assert.ok(remaining < 30_000, 'Set MODA_RESERVATION_TTL_SECONDS to a short value for the reservation test')
const deadline = Date.now() + Math.max(remaining, 0) + 6_000
let state
while (Date.now() < deadline) {
  const status = await fetch(inventory + 'reservations/by-order/' + winner.orderId, { headers })
  assert.equal(status.status, 200)
  state = (await status.json()).status
  if (state === 'expired') break
  await new Promise(resolve => setTimeout(resolve, 250))
}
assert.equal(state, 'expired')
assert.equal((await readOffer()).stock, offer.stock)
const lateReplay = await reserve(commands[winnerIndex])
assert.equal(lateReplay.result.reservationId, winner.reservationId)
assert.equal(lateReplay.result.status, 'expired')
assert.equal((await readOffer()).stock, offer.stock)

console.log('Verified Inventory hold contention, idempotency and expiry:', slug)
