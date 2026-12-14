# Database design

Each service owns and migrates its database. Keep foreign keys and uniqueness constraints within the owning database. Reference other services by IDs and use messages to maintain any local read projections.

The [entity model in the root README](../../README.md#postgresql-database-plan) defines the tables and migration sequence. This document specifies the transaction and lifecycle behavior to verify as those migrations are implemented.

| Relationship | Cardinality and ownership |
| --- | --- |
| Product → variant → seller offer | One product has many variants. Sellers can offer the same variant independently. |
| Seller offer → inventory → reservation | One stock pool per offer at launch. Each reservation carries an order line, quantity, expiry, and state. |
| Customer order → seller order → order item | One checkout creates a seller order per participating seller. Each item snapshots the offer terms at purchase. |
| Seller order → shipment or return | Shipments and returns can allocate subsets of order items. Quantity checks apply across all related records. |
| Payment attempt → provider event or refund | Provider event IDs and refund request keys prevent duplicate effects. Ledger entries link financial adjustments to their source. |

## Transactions and state

- Checkout and Orders stores a unique customer-scoped idempotency key and request fingerprint. Replay with the same key and payload returns the existing order. A different payload with that key returns a conflict.
- Offers and Inventory reserves offers in stable ID order and atomically reject insufficient availability. Store reservations as active, consumed, released, or expired. Confirming or expiring a reservation must change inventory at most once.
- Model payment, fulfillment, and returns as separate service-owned state transitions. Persist checkout coordination, outbox messages and consumer deduplication in each owning service as applicable. Use explicit guards for late payments, partial shipments and refunds, and seller ownership. Preserve immutable price and address snapshots needed for order history.
- Use foreign keys and unique or check constraints where the database can express an invariant. Use transactional locking or guarded writes for aggregate rules such as cumulative shipment and refund quantities.

## Schema operations

Catalog and Inventory apply numbered SQL migrations through Npgsql and record successful versions inside the same transaction. Test each service migration against a clean PostgreSQL database and an upgrade from the previous release. Prefer additive changes for rolling deployment, then remove obsolete columns in a later release after the application and data are verified. Check backup restoration before releasing order and payment workflows. Define retention and deletion rules for addresses, audit events, and financial records before production.

The first schema deliverable is a seeded catalog that preserves the current API contract and demonstrates multiple offers for one variant. Verify stable browse pagination, unique seller SKUs, and independent stock and price per seller.

Catalog product descriptions (`color`, `material`, `description`, `measurement_method`) are localized in `product_translations`. Garment measurements are owned by the shared Catalog variant, stored in `variant_measurements`, and use a stable per-variant key plus Turkish/English labels and a centimeter value. The additive `008_product_details.sql` migration keeps existing products valid with null descriptive fields and no measurement rows. Never place seller prices, stock, or shipping terms in this Catalog table.

Checkout owns immutable `checkout_orders.is_synthetic` provenance. Migration `004_order_is_synthetic.sql` gives existing orders the safe default `false` and rejects later flag changes; Checkout sets the flag from its server-side Development-only local payment simulator option. Fulfillment migration `002_synthetic_return_queue.sql` gives existing return requests `is_synthetic=false`, then copies the flag from Checkout's internal fulfillment projection when a customer requests a return. The Admin review query must filter on that stored flag, never on customer input, case text, price or the current environment. `fulfillment_admin_audit_events` belongs to Fulfillment and stores only allowlisted case/reason context and request metadata; it must not contain the submitted return reason.

`010_seller_catalog_requests.sql` adds a seller-scoped request queue and append-only event snapshots. A `(seller_id, submission_key)` key supports HTTP retry idempotency; a second unique `(seller_id, normalized brand/model/color fingerprint)` prevents repeated submissions from creating duplicate work. Store a payload hash so a reused key or product identity with changed details produces a conflict rather than silently discarding edits. A correction round advances the revision and carries a separate idempotency key. Persist image URLs, alt text, the seller's usage-right basis, the attesting account and attestation timestamp with the request; preserve prior submissions in request event JSON for audit. Record the Admin reviewer and time when request images are used in a draft, and preserve the draft image snapshot in the decision event. `matched_product_id` points to a shared product, while price and stock remain solely on seller offers. Draft creation, request status transition, decision event and Catalog Admin audit entry commit in one Catalog transaction.

Payments migration `009_admin_audit_search.sql` and Fulfillment migration `004_admin_audit_search.sql` add append-only, service-owned search-audit tables. Each stores the verified actor, permission, case reference, safe denial or review code, outcome, correlation ID, page size, result count, timestamp and a keyed HMAC-SHA-256 fingerprint of the normalized filter set. Raw filter values and cursors are not persisted. Payments migration `010_payment_case_reference_safety.sql`, Checkout migration `007_admin_case_reference_safety.sql`, and Fulfillment migration `005_admin_case_reference_safety.sql` scrub existing case references that contain 12 or more ASCII digits with optional `-`, `_`, or `.` separators, then constrain new records in the owning audit tables. Identity migration `014_admin_case_reference_safety.sql` applies the same rule to MFA recovery references and case-reference slots in Identity audit reasons while preserving verification evidence references and reason suffixes. The API and each service validate the same rule and replace rejected context with `missing-case` before writing a denial. Payments, Checkout and Fulfillment migrations disable only the append-only triggers needed for cleanup and restore them afterward; Identity audit tables have no append-only triggers. Their read ports query only local audit tables, unioning the Payments reconciliation, settlement-simulation, timeline and search records or the Fulfillment operational, return-queue, timeline and search records. Use keyset order `(created_at DESC, source_key DESC, id DESC)` with bounded parameterized filters and an exclusive UTC end date. Do not add cross-database joins, query return text or shipment tracking, or select Payments amounts/provider payloads/seller splits. Search audit records are immutable and must have a production retention decision.

Identity migration `013_service_audit_read_capabilities.sql` adds global-only `payments.audit.read` and `fulfillment.audit.read` capabilities and provisions each to existing bootstrap-marked Admins. These are separate from `payments.reconciliation.read`, `fulfillment.returns.read` and `orders.timeline.read`; they do not confer operational or mutation rights. Migration `014_admin_case_reference_safety.sql` scrubs sensitive legacy case references in MFA recovery and Identity audit rows and constrains new structured MFA case references. A recovery request whose reference is scrubbed while active no longer accepts the old reference and expires under its existing 10-minute lifetime.

When extending this migration, keep the normalized identity exact and conservative: brand, model and color distinguish requests, so similar product numbers or colors must not merge. Admin explicitly matches only a published product. Draft records stay unpublished until the existing Admin publication action runs. Verify seller isolation, retry behavior, distinct near-matches, corrections, Admin grant checks and the upgrade from migration 009.

## Additional feature data

| Owning service | Planned data |
| --- | --- |
| Identity and Sellers | Profile fields, verified contact details, saved addresses, seller onboarding, and private business data. Publish a limited boutique profile for browsing. |
| Customer Engagement | Unique customer and product favorites, reviews tied to eligible order items, moderation history, and an append-only rewards ledger keyed by source event. |
| Promotions | Campaigns, codes, eligibility rules, seller enrollment and redemption records. Apply usage limits transactionally and snapshot discounts in Orders. |
| Support | Conversations, participants, assignments, messages and attachment references. Paginate by message timestamp and ID and apply retention by conversation status. |
| Catalog, Identity and Support | Service-owned media metadata and object keys. Record visibility and attachment ownership with the related entity. |
