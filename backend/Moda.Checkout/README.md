# MODA Checkout and Orders

Checkout and Orders owns active carts, immutable quotes, customer orders, seller-order splits, order-line snapshots, idempotency keys, and reservation coordination. It keeps offer, variant, seller, and customer IDs as references; it has no cross-service foreign keys and does not write the Inventory or Catalog databases.

## Configuration and operation

The service listens on port `8080` and applies its numbered SQL migrations before accepting traffic. Use a separate PostgreSQL database for `ConnectionStrings__Store`. In Compose, other services reach it at `http://checkout:8080`; expose the API through Catalog rather than publishing this internal service.

Required settings:

| Setting | Use |
| --- | --- |
| `ConnectionStrings__Store` | Checkout-owned PostgreSQL database |
| `ServiceKey` | Authenticates Catalog requests and Checkout-to-Catalog lookups |
| `InventoryUrl`, `InventoryKey` | Internal offer lookup, reservation, and reservation recovery |
| `CatalogUrl` | Catalog published-variant lookup |
| `IdentityUrl`, `IdentityKey` | Approved-seller revalidation |
| `PromotionsUrl`, `PromotionsKey` | Resolve an opaque campaign code when a customer first adds an offer |
| `CheckoutPromotionsKey` | Distinct credential for Promotions' seller-scoped confirmed-order aggregate read |

Optional settings:

| Setting | Default | Bounds |
| --- | --- | --- |
| `QuoteTtlSeconds` | `300` | 30–3600 seconds |
| `WorkerPollMilliseconds` | `500` | 100–10,000 milliseconds |
| `WorkerLeaseSeconds` | `30` | 5–300 seconds |

Catalog validates the browser's Customer session, then forwards `X-Service-Key` and `X-Moda-Customer-Id` with the authenticated Identity subject ID. Every Checkout route rejects a missing/invalid service key; customer routes reject a missing or malformed customer ID. Checkout never trusts a customer ID from JSON, query parameters, or URL paths. Mutating requests also require `X-Moda-Request: 1`.

## Customer API

All routes are under `/api/v1` and require a validated Customer request from Catalog.

| Route | Input | Success |
| --- | --- | --- |
| `GET /cart?lang=tr\|en` | — | `200 { id, version, lines:[...] }` |
| `PUT /cart/items/{offerId}` | `{ "quantity": 2, "campaignCode": "..." }` (`campaignCode` optional) | `200` with the refreshed cart |
| `DELETE /cart/items/{offerId}` | — | `200` with the refreshed cart |
| `POST /checkout/quote?lang=tr\|en` | `{ "cartVersion": 7 }` | `200` with the immutable quote snapshot |
| `POST /orders` | `{ "quoteId": "uuid" }` and `Idempotency-Key` header | `202` with the newly accepted order; `200` for same-key/same-request replay |
| `GET /orders/{id}` | — | `200` only for the order's customer; `404` for missing or other-customer orders |

Cart lines are hydrated from the owning services for display:

```json
{
  "id": "cart-id",
  "version": 7,
  "lines": [
    {
      "id": "line-id",
      "offerId": "offer-id",
      "quantity": 2,
      "version": 1,
      "productName": "Canvas Tote",
      "variantLabel": "Sand · One size",
      "sellerId": "deniz",
      "sellerName": "Atelier Deniz",
      "unitPriceMinor": 64990,
      "currency": "TRY",
      "available": 8
    }
  ]
}
```

Cart lines contain item ID, offer ID, quantity and version. The cart record also holds an optional opaque campaign ID and a capture-lock flag; neither is present in the customer response. If an offer, published variant, or seller can no longer be resolved, its display and price fields may be null and `available` is zero; the customer can still remove that line. A cart can contain at most 100 offers so one order fits the Inventory reservation limit.

`PUT` sets a positive quantity; it does not increment. Zero/negative quantity returns `400 invalid_quantity`. Each successful change advances the cart version. `DELETE` is idempotent and returns the current cart. A cart with a pending reservation returns `409 cart_locked` for mutations and quote requests.

For social share attribution (issue #39), Checkout resolves a well-formed code through Promotions only when setting a cart item. The first successful add closes attribution capture for that basket; a valid code is stored as an opaque campaign ID, and later links cannot replace it. Removing the basket's last offer clears the old attribution lock so the next empty basket can capture its own first valid code. An invalid, revoked, or unavailable code does not block shopping. The ID is copied into the immutable quote and order, but is omitted from customer cart, quote, and order responses. Internal Promotions reporting accepts at most 500 distinct campaign IDs and requires `X-Moda-Checkout-Promotions-Key`, which must differ from Checkout's general `ServiceKey`. It returns only total paid/confirmed order counts and aggregate seller-order counts by purchased seller; these rows do not represent shipment or delivery status. It returns no customer/order identifiers.

Quote output follows the immutable `quoteId`, `cartVersion`, `issuedAt`, `expiresAt`, TRY subtotal, and seller groups contract in [the milestone](../../docs/ai/checkout-milestone.md#quote). Checkout accepts no client-supplied prices, seller IDs, totals, availability, or order lines. Quote creation verifies current offer activity, price, availability, current published variant descriptions, and active seller approval. Quotes do not reserve stock.

`POST /orders` accepts only a JSON object containing `quoteId`; extra body fields are rejected. Keys are scoped to the authenticated customer. Same key and same quote returns the same order resource whatever its current state; a different request fingerprint returns `409 idempotency_key_reused`. A quote can create at most one order; a different key for an already-used quote returns `409 quote_already_used`. An expired quote returns `409 quote_expired`; a cart changed since the quote returns `409 cart_changed`.

Orders contain `orderId`, `status`, `currency`, `merchandiseSubtotalMinor`, `reservationExpiresAt`, optional `failureCode`, and `sellerOrders`. Each seller order retains its seller ID/name, status, merchandise subtotal, and its immutable order-line snapshots. A replay returns the current resource, not the response captured at first acceptance.

Structured conflicts use `application/problem+json` with a stable `code`. Quote failures include `cart_empty`, `cart_changed`, `cart_locked`, and `offer_unavailable`. Deterministic reservation failures include `quote_changed`, `offer_inactive`, and `insufficient_stock`; the order stays readable as `reservation_failed` and the cart remains intact and unlocked.

## Reservation recovery and expiry

Checkout commits the order, seller-order split, immutable lines, cart lock, and serialized reservation command in one transaction. A background worker claims commands using database leases and `FOR UPDATE SKIP LOCKED`. It first asks Inventory for any result already committed under the order ID. A recovered committed Inventory result is authoritative and is processed without revalidation.

Before a first reservation request, Checkout revalidates offer activity and the quoted price/currency with Inventory, variant publication with Catalog, and seller approval with Identity. Missing/inactive offers, unpublished variants, or inactive sellers fail the order with `offer_inactive`; a changed price or currency fails with `quote_changed`. Network and service failures leave the command pending with exponential retry, not a fabricated order failure. Inventory's order ID and request fingerprint make replay safe after a timeout or restart.

An active reservation changes the customer and seller orders to `awaiting_payment`, stores Inventory's reservation ID/expiry, removes only the quoted cart lines, increments cart version, and unlocks the cart. A deterministic rejection changes both orders to `reservation_failed`, preserves cart lines, and unlocks it. A recovered already-expired reservation becomes `expired`.

The expiry reconciler only uses Checkout's database time to find candidates. It asks Inventory for each candidate and changes order/seller-order status to `expired` only after Inventory reports that authoritative state. This milestone does not capture payment, consume or release reservations, create shipments, or mark orders paid/confirmed/shipped. Payment and fulfillment remain deferred to later commercial decisions.

## Internal contracts

Checkout uses these authenticated service calls:

| Destination | Route | Body |
| --- | --- | --- |
| Inventory | `POST /internal/v1/offers/lookup` | `{ "offerIds": ["..."] }` |
| Inventory | `POST /internal/v1/reservations` | `{ "orderId": "...", "lines": [{ "orderItemId", "offerId", "quantity", "expectedUnitPriceMinor", "currency" }] }` |
| Inventory | `GET /internal/v1/reservations/by-order/{orderId}` | — |
| Catalog | `POST /internal/v1/catalog/variants` | `{ "ids": ["..."], "lang": "tr" }` |
| Identity | `POST /internal/sellers/active` | `{ "ids": ["deniz", "kiyi"] }` |
| Promotions | `POST /internal/v1/share-links/resolve` | `{ "code": "...", "variantId": "..." }` |

Inventory returns either an `active`/`rejected`/`expired` reservation record or a stable conflict code. Checkout retries timeouts and process restarts using the same order ID and exact persisted command. It treats `GET .../by-order/{orderId}` as the recovery check before a retrying `POST /reservations`.
