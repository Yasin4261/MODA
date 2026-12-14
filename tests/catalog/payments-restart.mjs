import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'

const paymentsKey = process.env.PAYMENTS_KEY
const inventoryKey = process.env.INVENTORY_KEY || 'local-inventory-key'
assert.ok(paymentsKey, 'PAYMENTS_KEY is required')
const state = JSON.parse(await readFile('/teststate/captured-payment.json', 'utf8'))

const headers = {
  'content-type': 'application/json',
  'X-Service-Key': paymentsKey,
  'X-Moda-Request': '1',
  'X-Moda-Payment-Signature': state.signature,
}
const attemptResponse = await fetch(`http://payments:8080/internal/v1/attempts/${state.attemptId}`, {
  headers: { 'X-Service-Key': paymentsKey },
})
assert.equal(attemptResponse.status, 200, 'captured attempt remains queryable after Payments restart')
const attempt = await attemptResponse.json()
assert.equal(attempt.status, 'captured')
assert.equal(attempt.orderId, state.orderId)

const replayResponse = await fetch('http://payments:8080/internal/v1/events', {
  method: 'POST',
  headers,
  body: JSON.stringify(state.event),
})
assert.equal(replayResponse.status, 200, 'persisted event replay succeeds after Payments restart')
assert.equal((await replayResponse.json()).status, 'processed')

const inventoryResponse = await fetch('http://inventory:8080/internal/v1/offers/lookup', {
  method: 'POST',
  headers: { 'content-type': 'application/json', 'X-Service-Key': inventoryKey },
  body: JSON.stringify({ offerIds: state.offerIds }),
})
assert.equal(inventoryResponse.status, 200)
const inventory = (await inventoryResponse.json()).offers
for (const expected of state.inventoryAfterCapture) {
  const actual = inventory.find(item => item.id === expected.id)
  assert.ok(actual)
  assert.equal(actual.onHand, expected.onHand, 'replaying a persisted callback after restart does not consume stock again')
  assert.equal(actual.reserved, expected.reserved)
}

console.log('Verified Payment attempt/event PostgreSQL persistence and idempotent replay after service restart:', state.orderId)
