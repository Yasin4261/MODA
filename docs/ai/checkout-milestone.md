# Cart and stock reservation milestone

This document records the original cart and stock reservation milestone for [GitHub issue #6](https://github.com/Yasin4261/MODA/issues/6), and remains the reservation contract. Release candidate `v0.1.0-rc.6` on `main` includes customer-owned delivery addresses, immutable quote/order destination and payable-total snapshots, a Development-only synthetic TRY 60 per-boutique fee, local sandbox payment, seller-scoped fulfillment reads and report-only settlement (PR #32; Compose run #54 passed). Read [payment milestone](payment-milestone.md) and [roadmap](roadmap.md) for current release gates. The synthetic delivery fee is a test fixture, never a production price; allocation to sellers remains undecided.

The reservation behavior below defines customer cart, quote, order, and stock reservation across Checkout and Orders and Offers and Inventory. It follows the ownership boundaries in the [architecture plan](architecture.md) and transaction rules in the [database plan](database.md). The implementation includes the checkout extensions described above.

## Decisions and scope

- **Checkout requires a signed-in Customer.** Checkout and Orders authorizes every cart, quote, and order by the authenticated customer ID. [Open decisions](decisions.md#open-project-decisions)
- **Checkout and Orders owns** carts, quotes, customer orders, seller orders, order-line snapshots, checkout idempotency, and coordination state. It keeps IDs for cross-service references and does not create cross-service foreign keys.
- **Offers and Inventory owns** seller offers, their authoritative prices and stock, reservation rows, reservation expiry, and the guarded stock updates. Checkout cannot reserve stock by writing another service's database.
- **Catalog owns** product and variant descriptions. Order lines snapshot the product, variant, offer, boutique, and price terms needed for customer order history.
- Each checkout creates one customer order and one seller order for each distinct seller represented by its lines. A seller is derived from the current offer record, never trusted from cart or order input.
- Persist money as integer minor units with currency `TRY`, using `bigint` in PostgreSQL as proposed in the [database plan](../../README.md#postgresql-database-plan). Initial totals cover merchandise only. They do not claim to include shipping, tax, promotions, commission, or any other undecided commercial amount.

Payment provider selection and commercial terms remain open in [open decisions](decisions.md). Live provider integrations, real shipping quotes, refunds, settlement transfers and the real boutique pilot remain deferred. The local sandbox and synthetic fulfillment/reporting code described above do not resolve those business or operational decisions.

## Customer contracts

All routes are under `/api/v1` as specified in the [API plan](api.md). They require a Customer session and use structured problem responses for failures.

### Cart

`GET /cart` returns the caller's active cart, its monotonically increasing `version`, and lines. A persisted line contains only `offerId`, positive `quantity`, and a line ID/version; displayed product, variant, boutique, current price, currency, and availability are read from their owning services and are not trusted cart facts.

`PUT /cart/items/{offerId}` accepts `{"quantity": 2}` to set that quantity on the caller's line and advance the cart version. `DELETE /cart/items/{offerId}` removes that caller's line and advances the version. There is at most one active cart per customer and at most one line per `(cart_id, offer_id)`. Use positive integer quantities and delete a line to remove its entire quantity.

Cart operations during `reservation_pending` return `409 cart_locked`. Once a reservation request succeeds or fails, Checkout unlocks the cart. On success it removes the quoted cart lines; on a deterministic failure it leaves them in place so the customer can review and quote again.

### Quote

`POST /checkout/quote` accepts `{"cartVersion": 7, "addressId": "uuid"}` and requires a customer-scoped `Idempotency-Key`. Checkout fingerprints the cart version and address ID. Same-key/same-request replay returns the original immutable quote without creating a second row or inflating campaign quote aggregates; reusing the key with changed input returns `409 idempotency_key_reused`. A new request reads the persisted cart, requires the submitted version to match, asks Offers and Inventory for current active offer terms and available quantity, reads product and variant labels from Catalog, and calculates totals from source data.

A successful response contains:

```json
{
  "quoteId": "opaque-id",
  "cartVersion": 7,
  "issuedAt": "2026-12-02T10:00:00Z",
  "expiresAt": "2026-12-02T10:05:00Z",
  "currency": "TRY",
  "merchandiseSubtotalMinor": 199970,
  "sellerGroups": [
    {
      "sellerId": "deniz",
      "sellerName": "Atelier Deniz",
      "merchandiseSubtotalMinor": 129980,
      "lines": [
        {
          "offerId": "offer-id",
          "variantId": "ecc8012b-271b-5700-b95c-1072bba1d8b4",
          "productName": "Canvas Tote",
          "variantLabel": "Sand · One size",
          "quantity": 2,
          "unitPriceMinor": 64990,
          "currency": "TRY",
          "lineSubtotalMinor": 129980
        }
      ]
    },
    {
      "sellerId": "kiyi",
      "sellerName": "Kıyı Studio",
      "merchandiseSubtotalMinor": 69990,
      "lines": [
        {
          "offerId": "another-offer-id",
          "variantId": "ecc8012b-271b-5700-b95c-1072bba1d8b4",
          "productName": "Canvas Tote",
          "variantLabel": "Sand · One size",
          "quantity": 1,
          "unitPriceMinor": 69990,
          "currency": "TRY",
          "lineSubtotalMinor": 69990
        }
      ]
    }
  ]
}
```

The five-minute quote lifetime is a proposed default. Checkout stores the immutable quote and its customer owner; its database clock decides whether it is valid. A quote is informational and does **not** hold stock. Quote creation returns `409 cart_empty` for a cart with no lines, `409 cart_changed` when the cart version changed, and `409 offer_unavailable` when an offer is inactive, the price cannot be quoted, or requested quantity exceeds current availability. Availability can change immediately after a quote.

### Order placement and reads

`POST /orders` accepts `{"quoteId": "opaque-id"}` and requires an `Idempotency-Key` header. A key is unique within the authenticated customer account. The request fingerprint covers the quote ID and every request body field. The quote must belong to the customer, remain unexpired at acceptance, and refer to the current cart version. A quote already used by another order returns `409 quote_already_used`.

Checkout creates the customer order, seller orders, immutable order-line snapshots, and a durable reservation command in one local transaction, then locks the cart while reservation is pending. The route returns `202 Accepted` with the order ID and `reservation_pending` status. `GET /orders/{id}` returns only that customer's order and seller-order breakdown. The response includes the current order status and, when reserved, the inventory-provided `reservationExpiresAt`.

The order resource contains `orderId`, `status`, `currency`, `merchandiseSubtotalMinor`, `reservationExpiresAt` (null until reserved), and `sellerOrders`. Each seller order contains `sellerOrderId`, `sellerId`, `sellerName`, its status and merchandise subtotal, and the same immutable order-line fields as the accepted quote.

On successful all-line reservation, Checkout sets the order and seller orders to `awaiting_payment`, stores the reservation ID and expiry, and unlocks the cart. This status means only that stock is held; the issue does not add a payment action. If Inventory rejects the request for changed terms or insufficient stock, Checkout sets `reservation_failed`, unlocks the cart without removing its lines, and returns a stable reason from order reads. The customer must request a fresh quote and use a new idempotency key for another attempt.

The milestone order states are `reservation_pending`, `awaiting_payment`, `reservation_failed`, and `expired`. There is no paid, confirmed, cancelled, or fulfillment state in this contract. When Inventory expires the hold, Checkout reconciles that authoritative status and moves the order and its seller orders to `expired`.

## Checkout to Inventory reservation contract

Checkout sends an authenticated internal request to Offers and Inventory with an `orderId` and one line for every order item: `orderItemId`, `offerId`, `quantity`, expected `unitPriceMinor`, and `currency`. These values come from the stored quote and order, not from a new client payload. Inventory resolves seller ownership and offer status from its own records and verifies that each current price and currency still match the accepted quote.

The internal command is `POST /internal/v1/reservations` with the order ID as its idempotency key:

```json
{
  "orderId": "order-id",
  "lines": [
    {
      "orderItemId": "order-item-id",
      "offerId": "offer-id",
      "quantity": 2,
      "expectedUnitPriceMinor": 64990,
      "currency": "TRY"
    }
  ]
}
```

On success, Inventory returns `reservationId`, `orderId`, `status: "active"`, its `expiresAt`, and each reserved line with `orderItemId`, `offerId`, `quantity`, `unitPriceMinor`, and `currency`. A business rejection returns a problem code and no partial hold. The order-scoped key and request fingerprint are derived and stored by Inventory, not supplied as authority by the customer.

Use a stable business code such as `quote_changed`, `offer_inactive`, or `insufficient_stock` for deterministic rejections. A repeated request for the same order and identical fingerprint returns the original result and does not change stock again. Reusing that order ID with a different fingerprint returns a conflict.

`GET /internal/v1/reservations/by-order/{orderId}` provides Checkout's recovery worker with the stored authoritative reservation result. Checkout retries the same order ID after timeouts or process restarts. The Inventory reservation record is the idempotency boundary even when Inventory committed but Checkout did not receive the response.

The initial hold duration is proposed as **15 minutes**, configured by Offers and Inventory and returned as an absolute timestamp. The project brief explicitly leaves reservation duration open, so this value needs product confirmation before implementation is enabled beyond local verification. Clients cannot choose or extend `expiresAt`; Inventory calculates it from its database clock.

## Persistence and concurrency invariants

Enforce these rules in the owning database wherever possible:

1. `carts`: one active row per customer. `cart_items`: unique `(cart_id, offer_id)`, positive quantity, and an item version that changes when its quantity changes.
2. `quotes`: immutable, customer-scoped snapshot of cart version, offer IDs, seller grouping, quantities, prices, currency, and expiry. An expired quote cannot create an order. A quote can be consumed by at most one order.
3. `orders`: unique `(customer_id, idempotency_key)` with a stored request fingerprint. Replaying the same key and payload returns the same order, regardless of its current state; reusing the key with a different payload returns `409 idempotency_key_reused`. Keep the key with the order so old retries cannot create a duplicate.
4. `seller_orders`: unique `(order_id, seller_id)`. `order_items` preserve the purchased variant, seller offer, SKU if available, names/labels, quantity, unit price, and currency independently of later catalog or offer edits.
5. `reservation_groups`: unique by order ID and request fingerprint. Reservation lines are unique by order item. Inventory remains the only owner of cross-checkout stock contention.
6. For every offer, `0 <= reserved <= on_hand`; availability is `on_hand - reserved`. Inventory locks offers in stable ID order and reserves all requested lines in one local transaction. It rejects the whole request if any offer is inactive, its quoted price changed, or any line lacks stock. Concurrent checkouts cannot commit a total reservation above `on_hand`.
7. Inventory writes each reservation line and increments the reserved quantity in the same transaction. Reservation expiry uses `expires_at <= database_current_time`; the expiry transition and decrement of `reserved` happen at most once. The sweeper is repeatable, and consume/release transitions cannot affect an already expired or released hold. Before checking availability on a locked offer, Inventory reclaims its expired reservations in that transaction so an overdue hold does not keep sellable stock blocked while the sweeper is behind.
8. Persist the checkout reservation command in the same Checkout transaction as the pending order. A worker may deliver it more than once; Inventory's order-scoped fingerprint makes that safe. Checkout stores and reconciles Inventory's returned status instead of inventing an independent expiry.
9. Cross-service IDs are ordinary IDs, never cross-database foreign keys. No screen or client can write `seller_id`, price, order ownership, reservation state, availability, or expiry directly.

The planned reservation states remain `active`, `consumed`, `released`, and `expired` per the [database plan](database.md). Issue #6 exercises `active` and `expired`. Payment-driven consumption and payment/cancellation-driven release are specified for the later payment decision and are not triggered in this milestone.

## Acceptance examples

1. An unauthenticated caller cannot read or mutate a cart, quote, or order. Customer A cannot read Customer B's cart, quote, or order by changing an identifier.
2. A cart containing offers from two boutiques produces one quote grouped under two seller groups. A successful order contains one customer order and exactly two seller orders, with each line and total derived from its own current offer.
3. A cart quantity of zero or a negative value is rejected. A quote whose cart version is stale is rejected. Changing an offer's price after quoting causes order reservation to fail with `quote_changed`; it does not reserve stock at the new unapproved price.
4. With one unit on hand, two customers can quote the same offer, but competing order requests yield exactly one active one-unit reservation. The other ends in `reservation_failed` with `insufficient_stock`; inventory still satisfies `reserved <= on_hand`.
5. Repeating `POST /orders` with the same customer key and quote returns the same order. Reusing that key with another quote returns a conflict. Replaying Inventory's internal reservation request does not increment reserved stock twice.
6. Advancing beyond `reservationExpiresAt` according to Inventory's database clock causes one transition to `expired` and releases the held quantity once. Re-running the expiry worker does not decrement it again, and a new checkout can reserve the released stock.
7. A deterministic reservation failure leaves the customer's cart intact and unlocked. A successful reservation clears only the cart lines represented by that order and leaves the cart ready for later additions.
8. No code path in this milestone creates a payment attempt, interprets a provider event, marks an order paid/confirmed, or creates a shipment. Those paths require the open payment, commercial, and fulfillment decisions.

## Verification

Run the API and PostgreSQL dependencies through Docker Compose, then exercise the same-offer contention, same-key replay, different-payload conflict, and expiry scenarios against PostgreSQL. Use a short test-only reservation TTL; do not make production expiration depend on application-host clocks or sleeps. Keep the API contract and its React consumers in sync, and record the targeted concurrency and replay results on issue #6's pull request following the [GitHub workflow](github-workflow.md).
