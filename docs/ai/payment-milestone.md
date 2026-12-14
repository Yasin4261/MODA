# Payment and checkout transition contract

This contract defines the next step after the [cart and reservation milestone](checkout-milestone.md), for [GitHub issue #22](https://github.com/Yasin4261/MODA/issues/22). It covers delivery address and fee snapshots, payable totals, payment attempts, and late payment confirmations. Release candidate `v0.1.0-rc.6` on `main` includes the initial synthetic checkout/payment/fulfillment slice (PR #32; Compose run #54 passed). The real provider, delivery, refund and payout behavior remains open and is not enabled.

The merged `main` baseline creates customer orders and seller-order splits, snapshots product and offer terms, and requests an all-line Inventory reservation. RC.6 extends it with customer-owned address snapshots, Development-only synthetic delivery totals, local simulated payment, confirmed-order fulfillment and report-only weekly settlement. Keep [checkout-milestone.md](checkout-milestone.md) as the contract for cart and reservation behavior.

## Ownership and decision gates

Checkout and Orders owns the customer order, seller-order splits, accepted purchase and delivery snapshots, payable total, and the order's transition into fulfillment eligibility. Identity owns saved customer addresses. Offers and Inventory owns stock reservations, expiry, consume, release, and any recovery reservation. Payments and Settlements owns payment attempts, provider references, signed event intake, event deduplication, captures, reversals, and payment ledger records. Services exchange IDs and durable, idempotent messages; they do not share tables or cross-service foreign keys.

The API and domain contract remain provider-neutral. On 14 December 2026, the marketplace owner confirmed 0% MODA platform commission for the first 12 months from live launch, comparison of iyzico/PayTR/ZiraatPay offers, and a local simulator while offers are pending. Seller-arranged shipping/tracking, customer return requests through MODA, and weekly simulated settlement are the planning flow. Do not enable live charges or payouts until the remaining commercial decisions and provider terms are approved.

| Decision | Pilot proposal | Still needs confirmation |
| --- | --- | --- |
| Payment provider | Compare iyzico Marketplace, PayTR Pazaryeri and ZiraatPay. Use a provider-neutral local simulator while offers and credentials are pending. | Select a provider, confirm hosted checkout and two-seller/partial-refund support, merchant of record, collection flow, production credentials, and provider account setup. Provider-specific fields stay inside an adapter. |
| Delivery fee | Each boutique ships its own parcel and records tracking. Quote one delivery charge per seller group; use TRY 60 only as a synthetic fixture. | Actual fee source, free-shipping rules, delivery promise, return carrier and who bears costs remain open. A missing or failed delivery quote is an error, never an implicit zero fee. |
| Commission | Apply 0% MODA platform commission for the first 12 months from live launch. Keep any provider fee as a separate cost; do not infer who absorbs it. | Owner confirmed the first-year rate. Decide provider-fee allocation and record any post-year-one rate before it applies. The 8%, 10%, and 12% scenarios are not commitments. |
| Returns and refunds | Customer submits withdrawal/return notices through MODA. The boutique records parcel receipt and condition; an explicitly authorized Support/Operations role handles provider actions. Use synthetic partial-return events in testing. | Confirm provider refund API and timing, case authority, statutory deadlines, partial-refund ledger rules, and return-carrier cost with counsel and provider. This document grants no person a discretionary refund permission. |
| Seller settlement | Reconcile eligible seller lines weekly in the local simulator; do not move funds. | Confirm payout trigger, timing, reserve, hold and release authority with Finance, Operations and the selected provider. |
| Tax and receipt treatment | No new tax line or tax calculation is implied by this contract. | Finance must specify whether displayed prices and delivery fees are tax-inclusive, invoice responsibilities, and the required receipt fields before live payment. |

The automatic reversal required for a captured payment that cannot be fulfilled is a payment-safety compensation path, not a discretionary return refund. Finance and Operations must approve that path before live payment is enabled. If it is not approved, keep the feature in sandbox and leave such orders in a staffed reconciliation queue without fulfillment.

## Address, delivery, and quote snapshot

The signed-in Customer selects a saved address owned by that Customer. The proposed `POST /checkout/quote` request adds an `addressId` to the current `cartVersion` request. Delivery options, if offered, must be selected from options returned by the server; the client never supplies a seller ID as authority, a delivery price, a total, or an arbitrary carrier service. Checkout derives seller groups from the stored cart and asks the owning delivery adapter for one valid charge per seller group.

The quote stores the selected address and delivery terms that the customer reviewed. The address snapshot should contain only fields needed for the parcel: recipient name, contact phone, country, province/city, district, neighborhood, postal code when available, address lines, and optional delivery instructions. A saved-address edit after quote issuance does not rewrite that quote. A new address or delivery selection requires a new quote. Set the checkout quote's `expiresAt` to the earliest expiry among its merchandise and delivery terms. When that time passes, the customer reviews a fresh quote before payment.

On order acceptance, Checkout copies the reviewed address and delivery snapshots into the order and each relevant seller order. Later edits to a saved address, boutique profile, carrier settings, or fee schedule do not rewrite order history. The customer can read their own full order snapshot. A seller can read only its seller-order delivery snapshot and only when the order is confirmed for fulfillment. Keep addresses and delivery instructions out of logs, payment-provider metadata, and other sellers' responses; apply the security and retention rules in the [security plan](security.md).

Each seller order has exactly one delivery snapshot for this milestone:

- `deliveryOptionCode` and display label, if the chosen delivery model exposes options;
- `deliveryFeeMinor`, `currency`, and the delivery quote's expiry/reference;
- a promised delivery window only when the quote source supplied one.

Use integer minor units (`bigint` in PostgreSQL) and currency `TRY`, as in the existing checkout contract. A free delivery quote is an explicit zero. Once an order is accepted, its delivery fee and address are immutable. Checkout does not create one combined parcel for several boutiques.

## Totals and commercial snapshot

Every customer-visible amount is calculated and persisted by Checkout from trusted quote and delivery responses. No client amount is accepted. For this milestone, assuming no separately approved discounts or tax lines, calculate:

```text
lineMerchandiseMinor = unitPriceMinor × quantity
sellerMerchandiseSubtotalMinor = sum(seller order lineMerchandiseMinor)
merchandiseSubtotalMinor = sum(sellerMerchandiseSubtotalMinor)
deliveryTotalMinor = sum(sellerOrder.deliveryFeeMinor)
sellerPayableMinor = sellerMerchandiseSubtotalMinor + sellerOrder.deliveryFeeMinor
payableTotalMinor = merchandiseSubtotalMinor + deliveryTotalMinor
```

Use checked integer arithmetic and reject a quote if a line or aggregate overflows the supported amount. Require `payableTotalMinor` to equal the sum of seller-order payable amounts. Return and show `merchandiseSubtotalMinor`, `deliveryTotalMinor`, each seller's merchandise subtotal and delivery fee, and `payableTotalMinor` before the customer places the order. A later discount or tax feature must add explicit, snapshotted total components and update this equality; it cannot silently change the displayed amount.

For example, seller Deniz's merchandise subtotal of `129980` plus a `2990` delivery fee gives `132970`; seller Kıyı's `69990` plus a `4990` fee gives `74980`. The customer approves `merchandiseSubtotalMinor: 199970`, `deliveryTotalMinor: 7980`, and `payableTotalMinor: 207950` in TRY. The 10% commission simulation would be `12998` and `6999` for those seller orders under ordinary minor-unit rounding, but those values are not part of the customer charge and must not be deducted from the order total.

Snapshot the order lines already defined by [checkout-milestone.md](checkout-milestone.md) and additionally retain the seller SKU when one exists. Snapshot seller identity/name, recipient/address, each seller delivery fee and option, the full total breakdown, and any confirmed commission inputs alongside the seller order. After acceptance, payment requests and callbacks use the stored `payableTotalMinor` and currency. They never re-read current offer prices, current delivery rates, or current address data to calculate a different charge.

## Order and payment-attempt states

The entire multi-seller order is one customer payment. A successful payment confirms all seller orders together only after Inventory confirms consumption of the complete reservation. No seller may fulfill a partial subset of a payment-confirmed multi-seller order under this contract.

| Order state | Meaning and allowed transition |
| --- | --- |
| `reservation_pending` | Existing state: the durable Checkout command is requesting all order-line stock. |
| `reservation_failed` | Existing state: Inventory rejected the all-line request. No payment attempt can be created. |
| `awaiting_payment` | Existing state: Inventory reports an active reservation. Payment may start or retry while this hold remains active. A failed or cancelled attempt leaves the order here if Inventory still reports the hold active. |
| `expired` | Inventory authoritatively expired the reservation before Checkout accepted a successful payment. No new ordinary payment attempt may start. A later provider success moves the order to reconciliation. |
| `confirmed` | Payments reports a verified captured/final-success outcome and Inventory acknowledges idempotent consumption of the whole active or recovered reservation. This is the first state eligible for seller fulfillment. |
| `payment_reconciliation` | A provider result is ambiguous, mismatched, duplicated, or successful after the original reservation expired. Block fulfillment, seller address access, and settlement while reconciliation is open. It can move to `confirmed` only after stock is reserved and consumed, to `payment_reversal_pending` when an authorization or capture must be voided/reversed, or back to `expired` after every attempt is conclusively failed/cancelled and no authorization or capture remains. |
| `payment_reversal_pending` | An authorization must be voided or a captured amount reversed because fulfillment cannot be secured, or a duplicate capture was found. Keep fulfillment blocked until the provider confirms the void/reversal. Retry with the same provider idempotency key and retain an operations alert. |
| `payment_reversed` | Provider confirms the required full reversal. Terminal for fulfillment. Preserve the original order and totals for history. |

Payment attempts are separate records owned by Payments and Settlements. Normalize provider results to `creating`, `requires_action`, `pending`, `authorized`, `captured`, `failed`, `cancelled`, `unknown`, `reversal_pending`, or `reversed`. A provider authorization alone is not a captured payment and cannot confirm the order. An `unknown` provider result must be reconciled before another attempt is allowed. A failed or cancelled attempt can be retried with a new idempotency key only while Inventory still reports an active reservation.

The proposed customer endpoint is `POST /orders/{id}/payment-attempts`, requiring a customer-scoped `Idempotency-Key`. Before creating a provider session, Checkout verifies the order was accepted using an unexpired quote and that Inventory still reports its reservation as active; no attempt can start after the hold expires. The attempt/session expiry cannot exceed the Inventory reservation expiry. The endpoint accepts no amount or currency. It returns an opaque `attemptId`, `status`, server-calculated amount/currency, and a provider-neutral next action such as a hosted redirect. Use hosted checkout or provider-managed payment fields; MODA must not receive or persist card number, security code, or raw payment credentials. `GET /orders/{id}` exposes the order payment status and attempt summaries without exposing provider secrets. The API plan's `POST /webhooks/payments/{provider}` terminates in Payments; a browser redirect or customer-submitted success is never proof of payment.

## Idempotency, event intake, and transitions

Keep three independent idempotency boundaries:

1. `POST /orders` retains the existing unique `(customer_id, idempotency_key)` and quote fingerprint. Same key and same request returns the existing order; changed request returns `409 idempotency_key_reused`.
2. Payment-attempt creation stores a request fingerprint over the order ID and allowed body fields, unique within the customer account. Repeating the same key and request returns the same attempt. Reusing a key for a different order or body returns `409 idempotency_key_reused`. Only one unresolved attempt may exist for an order; an unknown/pending provider result blocks a second attempt until reconciled.
3. Payments deduplicates verified provider events by `(provider, provider_event_id)` in an inbox. Each provider operation uses a stable idempotency key derived from the persisted `attemptId` and operation type. Creation, capture and reversal use distinct keys, and retries of the same operation reuse its key. A timeout retries/query-reconciles the same attempt; it never silently creates another charge.

Enforce a single accepted capture per customer order across all attempts. Record provider intent/capture references and retain the source attempt for every capture or reversal. A later success from another attempt must not confirm or consume stock a second time; it enters reconciliation and the duplicate capture is reversed. Out-of-order failure events cannot roll back an already captured/confirmed order. The callback adapter verifies the provider signature before recording a financial event, then reconciles order ID, attempt ID, amount, currency, account, and provider status against the stored attempt. A mismatch is quarantined for reconciliation and never confirms the order.

Payments persists the verified event and an outbox message in one local transaction. Checkout consumes it at least once using an inbox/deduplication key, locks the order, and checks Inventory's authoritative reservation state. Only a verified final captured outcome for the exact stored `payableTotalMinor` and currency can request reservation consumption. The Inventory consume operation must be idempotent and atomic across every seller line. Checkout sets the order and all seller orders to `confirmed` only after the consume result is authoritative. If a service times out after committing, query by stable operation ID before retrying; do not infer failure from a missing response.

## Late confirmation after reservation expiry

The Inventory database clock and returned reservation state decide whether stock is held; a provider event timestamp or Checkout's local clock cannot revive an expired reservation. An attempt created while the hold was active can still have a delayed provider result after expiry, so Checkout must reconcile that attempt instead of treating expiry as proof that no payment can settle. A pending or unknown result keeps the order in `payment_reconciliation` and blocks fulfillment and another attempt until Payments queries the provider. If the provider definitively reports failure/cancellation with no authorization or capture, return the order to `expired`. If it reports an authorization without capture, do not confirm or consume stock: first request an all-line recovery reservation under a durable recovery operation ID. When recovery succeeds, capture the exact stored amount using the same attempt and its stable capture-operation idempotency key, then consume the recovered reservation and confirm only after both results are authoritative. If recovery fails, or capture is definitively declined, release any recovery hold and void the authorization as applicable; remain blocked until those outcomes are confirmed. A captured success follows this sequence:

1. Move the order to `payment_reconciliation`. Do not expose it to sellers for fulfillment or make it eligible for settlement.
2. Ask Inventory to atomically reserve every original order line under a new, durable recovery operation ID. Recovery uses the immutable order quantities and price snapshot and cannot reprice the customer order. Inventory verifies the seller offers remain eligible and all requested stock is available. A partial recovery is forbidden.
3. If Inventory accepts the full recovery reservation, consume it idempotently. Move the order and every seller order to `confirmed` only after Inventory acknowledges consumption.
4. If Inventory rejects recovery because the seller/offer is no longer fulfillable or any line lacks stock, or authoritatively reports that a recovered hold expired or could not be consumed after capture, release or reconcile any remaining hold, move to `payment_reversal_pending` and ask Payments to void the authorization or reverse the full captured payable amount, as the provider's actual state allows. Do not create shipments or partially fulfill. Mark `payment_reversed` only after provider confirmation. An uncertain consume result stays blocked while Inventory is queried by the stable operation ID. Provider outages leave the order blocked and alerted until the retry or operations workflow resolves it.

The existing Inventory schema has `UNIQUE(order_id)` on `inventory_reservations` and `UNIQUE(order_item_id)` on reservation lines. A recovery reservation cannot reuse those keys. Before implementing this contract, migrate Inventory to give each reservation operation/generation its own stable idempotency key and allow a later generation to retain lines for the same order items. Preserve the original expired reservation record for audit. A recovery retry with the same generation and fingerprint returns the original result; a different fingerprint conflicts. The ordinary reservation TTL and recovery TTL are determined by Inventory, returned as timestamps, and never extended by the browser.

If reservation expiry wins a race with a payment callback, serialize Checkout's order transition and query Inventory before acting. The only acceptable outcomes are: Inventory consumed the active reservation and the order becomes `confirmed`; or Inventory expired it and the order follows this reconciliation path. Never leave an order both fulfillable and awaiting payment, and never ship based only on a provider browser redirect.

## Persistence additions

Add service-owned migrations rather than changing current behavior in place:

- Checkout and Orders adds immutable address, per-seller delivery, and amount breakdown snapshots to its quote, order, and seller-order records. Keep TRY minor-unit checks, positive quantities, nonnegative delivery amounts, total-equality checks where practical, and cross-service IDs without foreign keys.
- Payments adds `payment_attempts`, a provider-event inbox unique on provider/event ID, a durable outbox, and reversal/capture references. Add database constraints for customer-scoped attempt idempotency, one unresolved attempt per order, and at most one accepted capture per order. Persist expected amount/currency on the attempt.
- Inventory adds idempotent consume/release and recovery-generation operations, guarding reservation state and stock counters in the owning transaction. Duplicate commands cannot decrement, reserve, or consume twice.
- Delivery/fulfillment adds a quote port that returns one verified fee per derived seller order and an expiry. The exact owning service and carrier integration remain a product/architecture decision.

Keep address data private and separate from provider metadata. Store only provider tokens and opaque references needed to query an attempt; never save raw card data. Retain the audit trail for payment, capture, consume, recovery, and reversal so an operator can reconcile an interrupted checkout.

## Weekly settlement simulation — report only

The local pilot may produce a weekly seller settlement **simulation** from captured `payment_seller_splits`. It is a persisted report snapshot, not a payout instruction or a financial ledger. The Admin supplies an exact Monday–Sunday date range. Both boundaries are interpreted as calendar dates in `Europe/Istanbul`; the run records its UTC start-inclusive and end-exclusive timestamps and `generatedAt` so the report is clear about its as-of time. A snapshot may cover the current week, but it does not predict the remaining days or represent a final payable amount.

For each captured TRY seller split, the report displays gross captured amounts by seller and order. It uses the owner-selected 0% MODA commission assumption for the first 12 months from live launch. No launch date is configured, and no post-year-one rate is inferred. Provider fees are not calculated, allocated, or deducted. Returns are not deducted or approved: Payments asks Fulfillment whether each captured order has any return request and sets `returnReviewRequired` for human review. If that lookup is unavailable or does not resolve the captured order, the run fails without persisting a report; an unavailable source must never appear as “no return request.”

The exact date window is the idempotency key. The first successful run persists the captured split totals, per-order return-review flags, commission assumptions, fee treatment, actor, and generation time. Repeating that Monday–Sunday window returns the same immutable snapshot even if payment or return records later change. Each create/replay is audited. The database enforces 0 commission, no provider-fee calculation or deduction, and `moneyTransferExecuted = false`.

This simulation does not set a seller balance, make a payout eligible, approve a return, issue a refund, create a provider batch, or move funds. Finance and Operations still need to decide payout timing, reserves/holds, provider-fee allocation, refund authority, tax and receipt handling, and the post-year-one commission before any live settlement feature can be enabled.

## Local payment exception queue — read only

The issue #16 increment exposes `GET /api/v1/admin/payment-exceptions?limit=&cursor=` through the API gateway for `local_simulator` attempts in `reconciliation_required`. It uses the separate global `payments.reconciliation.read` capability and requires an opaque ASCII case reference and reason code for each page read. Successful reads use the allowlisted `late_capture_review` code; denials use server-selected safe codes, and caller-supplied reason text is ignored. The Admin form warns staff not to place customer or payment data in the case reference. Payments checks the shared service key, a separate gateway-only credential, and the exact capability before querying only its own database; API and Payments alone receive the gateway credential, which differs from the shared key. The page is bounded to 50 rows and ordered by `(updated_at DESC, attempt_id DESC)` with an opaque cursor. The current gateway limits authenticated reads to ten per minute per verified account ID in each API process; use a shared limiter before deploying multiple API replicas.

The response is a minimal operational projection: attempt and order IDs, provider, status, amount/currency, capture-reported and update times, latest capture-event ID and rejection code. It omits customer identity/contact details and seller splits. Payments persists successful reads and authenticated gateway denials with actor, capability, global scope, opaque case reference, reason code, outcome, correlation ID, result count and timestamp. Anonymous requests receive `401` at the gateway and do not create Payments audit writes. Invalid case context or pagination returns an error and is not allowed to read the queue. Migration `007_payment_exception_reason_codes.sql` converts the original free-text audit column in `006` to an allowlisted code and installs the case-reference constraint in the same Payments migration transaction. The Payments audit retention and deletion schedule is not approved and must be decided before production.

The Admin UI labels the queue as local simulator and read only. It has no capture, refund, release, return-decision or payout action. This view does not confirm that an external provider captured funds and it does not resolve the order. Provider references, external reconciliation procedures, and any mutation workflow remain disabled until provider, merchant-of-record, fee, refund, legal and operational decisions are approved under #18.

## Acceptance examples and verification

| Scenario | Required result |
| --- | --- |
| Customer quotes items from two boutiques | One order quote contains two seller groups, two independently quoted delivery fees, and `payableTotalMinor = merchandiseSubtotalMinor + deliveryTotalMinor`. Every seller and order subtotal adds to the same total. The customer sees the full amount before placing the order. |
| Address or delivery settings change after quote/order | The accepted quote/order keeps the reviewed address and fees. A new quote is required for a changed address or service. The old order snapshot and payable total do not change. |
| Customer submits payment before reservation succeeds or after it expires | The request is rejected with a stable state conflict. No provider session or charge is created. |
| Customer retries payment-attempt creation with the same key | The same attempt and provider session are returned. Reusing the key with a different order/body conflicts. A network timeout retries the same provider idempotency key. |
| Provider event is unsigned, replayed, out of order, or has a different amount/currency | Unsigned or mismatched input cannot mutate the order. A verified replay applies once. Stale failure cannot undo a captured order. A mismatch enters reconciliation and blocks fulfillment. |
| Active hold and exact captured amount | Payments records one capture; Inventory consumes the whole reservation once; Checkout and all seller orders become `confirmed`. Replayed events/commands do not change stock or totals again. |
| Payment fails while the hold remains active | The attempt becomes failed; the order can retry with a new key while the Inventory hold is active. A failure does not free stock early. |
| Admin simulates an Istanbul Monday–Sunday window | The report snapshots captured TRY seller splits, shows 0% commission under the owner-selected first-year pilot assumption, and records that provider fees were not calculated/deducted and no transfer occurred. Repeating the exact date window returns the same snapshot. |
| A captured order has a Fulfillment return request | The order is flagged `returnReviewRequired` for a human. The report does not subtract, approve, or refund it. If the Fulfillment lookup is missing or unavailable, the report is not persisted. |
| Hold expires before any successful capture | Inventory expiry is reconciled, the order becomes `expired`, and no new normal payment attempt or fulfillment is allowed. |
| An attempt created under an active hold reports `pending`, `unknown`, or `authorized` after expiry | The order remains blocked in reconciliation while Payments queries the same attempt. A final no-charge failure returns it to `expired`; authorization alone never confirms it. Capture is allowed only after a full recovery reservation succeeds, otherwise void the authorization and wait for provider confirmation. |
| Captured success arrives after expiry and stock is recoverable | The order stays blocked during reconciliation; Inventory creates a new atomic reservation generation at the original order terms, consumes it once, then Checkout confirms all seller orders. |
| Captured success arrives after expiry but recovery cannot reserve every line | No seller fulfills any line. Payments performs a full void/refund according to provider state. Duplicate reversal messages are safe. The order remains blocked until the provider confirms the reversal, then becomes `payment_reversed`. |
| Two attempts report successful captures for one order | At most one is accepted for fulfillment. The other capture is associated with its originating attempt and reversed; it cannot create another stock consume or shipment. |
| Customer A tries to read Customer B's attempts/address; one seller reads another seller's order | Access is denied. Seller delivery data is scoped to its own seller order and becomes available only after order confirmation. |
| Worker restarts between provider response, event persistence, and Inventory consume | Outbox/inbox recovery and stable operation IDs produce one final order state, one accepted capture, and at most one stock consume. No application-host sleep is used for expiry assertions. |

Before shipping, run the existing checkout integration scenarios for cart idempotency, competing stock reservations, and expiry, then add PostgreSQL-backed payment and recovery tests. Exercise provider sandbox callback verification, duplicate and out-of-order events, amount/currency mismatch, provider timeouts, restart recovery, and late success with both successful and failed recovery reservations. Validate migrations on a clean database and an upgrade from the current Checkout/Inventory schemas. Add a responsive storefront journey that shows the address, per-boutique delivery fees, total, provider action, pending/failure/reconciliation, and confirmed state through the Nginx proxy. Keep provider credentials synthetic in local Compose and record the sandbox and reconciliation results on issue #22's pull request.

Production readiness also requires the provider, merchant-of-record, actual delivery rates, provider-fee allocation, tax/receipt, real payout, statutory refund, and late-payment compensation decisions to be recorded by their owners. Provider-neutral contracts and local simulator tests do not close those business decisions.
