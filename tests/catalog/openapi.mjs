import assert from 'node:assert/strict';

// Collect only on the private Compose network. Keep stdout valid JSON for CI.
const expected = {
  'api-public': ['api', 'public', '/api/catalog/products'],
  'api-internal': ['api', 'internal', '/internal/v1/catalog/variants'],
  'identity-internal': ['identity', 'internal', '/internal/sessions/validate'],
  'inventory-internal': ['inventory', 'internal', '/internal/v1/offers/lookup'],
  'checkout-internal': ['checkout', 'internal', '/internal/v1/campaign-conversions'],
  'payments-internal': ['payments', 'internal', '/internal/v1/attempts'],
  'fulfillment-internal': ['fulfillment', 'internal', '/internal/v1/admin/return-requests'],
  'engagement-internal': ['engagement', 'internal', '/internal/v1/customers/{customerId}/favorites'],
  'promotions-internal': ['promotions', 'internal', '/internal/v1/share-links/resolve'],
};

const requiredReviewPaths = {
  'api-public': [
    '/api/v1/products/{id}/reviews',
    '/api/v1/order-items/{id}/review',
    '/api/v1/admin/reviews',
  ],
  'checkout-internal': ['/internal/v1/review-eligibility/{orderItemId}'],
  'engagement-internal': ['/internal/v1/reviews/products/{product}', '/internal/v1/reviews/pending'],
};

const documents = {};
const keys = {
  identity: process.env.IDENTITY_KEY,
  inventory: process.env.INVENTORY_KEY,
  checkout: process.env.CHECKOUT_KEY,
  payments: process.env.PAYMENTS_KEY,
  fulfillment: process.env.FULFILLMENT_KEY,
  promotions: process.env.PROMOTIONS_KEY,
  engagement: process.env.ENGAGEMENT_KEY,
};
for (const [name, [service, audience, requiredPath]] of Object.entries(expected)) {
  if (keys[service] !== undefined) assert.ok(keys[service], `${service}: missing service key`);
  const headers = keys[service] ? { 'X-Service-Key': keys[service] } : {};
  const response = await fetch(`http://${service}:8080/openapi/${audience}.json`, { headers });
  assert.equal(response.status, 200, `${name}: OpenAPI endpoint`);
  const document = await response.json();
  assert.match(document.openapi, /^3\./, `${name}: OpenAPI version`);
  assert.ok(document.paths?.[requiredPath], `${name}: missing ${requiredPath}`);
  for (const path of requiredReviewPaths[name] ?? [])
    assert.ok(document.paths?.[path], `${name}: missing ${path}`);
  for (const path of Object.keys(document.paths)) {
    assert.doesNotMatch(path, /(?:local-simulator|settlement-simulation|denied-read|\/simulate(?:-failure)?(?:\/|$)|\/openapi\/|\/health(?:\/|$))/i, `${name}: excluded route`);
    if (audience === 'public') {
      assert.doesNotMatch(path, /^\/internal\//i, `${name}: internal route in public contract`);
    } else {
      assert.match(path, /^\/(?:internal|api\/v1)\//, `${name}: unexpected route`);
    }
  }
  documents[name] = document;
  console.error(`${name}: ${Object.keys(document.paths).length} paths`);
}
process.stdout.write(JSON.stringify({ formatVersion: 1, documents }, null, 2) + '\n');
