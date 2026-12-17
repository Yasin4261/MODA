# Synthetic social campaign funnel

Issues [#39](https://github.com/Yasin4261/MODA/issues/39) and [#46](https://github.com/Yasin4261/MODA/issues/46) define a small synthetic Instagram/TikTok share-link funnel. It supports a seller creating a deep link for one active offer, a shopper viewing the product and choosing a size, first-touch cart attribution, and seller-scoped aggregate reporting. The flow exists for product and system rehearsal. It does not represent ad reach, unique shoppers, or live commercial performance.

## Service ownership

| Owner | Data and transitions |
| --- | --- |
| Catalog | Stable category identity per product, active product variants, localized measurement guides. A reclassification changes the product category ID when the Turkish label changes or an Admin draft is published. |
| Promotions | Seller-owned Instagram/TikTok link, SHA-256 code digest, revocation state, raw page-load total, category ID/label snapshot, size-selection and measurement-guide-open totals by campaign and selected variant. |
| Checkout | First-touch capture closes on the basket's first successful add. If that add includes a valid active campaign, Checkout stores the campaign ID; missing, invalid, revoked, inactive-source or unavailable codes leave the basket unattributed. Later links cannot claim a non-empty basket; removing its last item opens a new capture window. |
| Inventory | Boutique-owned offers, current activity, availability and price. Promotions reads eligibility and never writes Inventory data. |

Catalog normalizes category keys in PostgreSQL using the same `lower(regexp_replace(btrim(label), '\s+', ' ', 'g'))` expression for migration backfill and runtime creation. A seller link snapshots the Catalog category ID and Turkish display label at creation. Later reclassification does not rewrite historical reports, and fit interaction validation follows the product/variant identity rather than the snapshot category label.

## Event and count semantics

- **Page load:** one raw POST per product-page load with a valid active link, exact product/linked variant, and active source offer. A page reload is another event. No browser or visitor identity is used.
- **Size selection:** one aggregate increment when the shopper changes to another active variant while a valid campaign fragment is present. The counter is grouped by the selected Catalog variant.
- **Measurement guide open:** one aggregate increment when the shopper expands the accessible size guide for the selected variant. Closing it does not subtract or increment.
- **Successful cart addition:** The basket's first successful add closes its capture window whether or not a code was supplied. Checkout stores the campaign ID and increments the attributed cart-add aggregate only when the supplied code resolves to a valid active campaign. A missing, invalid, revoked, inactive-source or unavailable code does not block shopping, but later links cannot claim that non-empty basket. Removing the last cart line opens a new first-touch window.
- **Quote:** Checkout increments only for a newly created quote. Same-key/same-request replay returns the saved quote without another increment; changed input with that key returns a conflict.
- **Payment attempt:** Checkout's aggregate started/failed/captured counts follow payment-attempt creation and outcome transitions with retry deduplication. A capture count is recorded in the same Checkout transaction that confirms a paid order.
- **Confirmed paid order:** Checkout reports only orders with both confirmed status and a captured payment. It reports seller-order totals by purchased boutique; those are not fulfillment or delivery metrics.

Every page-load and fit count is raw, replayable, and non-unique. There is no per-fit-event receipt table. Seller reports do not include customer, session, cart, order, IP, device, or raw campaign-code analytics identifiers. The payment-attempt deduplication digest stays inside Checkout and is never returned. The report has no conversion percentage because replayable raw page loads cannot serve as a defensible denominator.

## Route and report behavior

The customer storefront sends anonymous, same-origin requests to `POST /api/v1/share-links/views`, `POST /api/v1/share-links/interactions/size-selection`, and `POST /api/v1/share-links/interactions/measurement-guide-open`. Share links identify the source boutique in the product URL so the detail page opens that boutique’s listing. The code lives in the URL fragment, is sent only in the POST body, and is not sent to external origins through the `no-referrer` policy. Invalid, revoked, inactive-offer, wrong-product, wrong-variant, or malformed-slug requests return `counted: false`; they do not block the product page or its available offers.

The authenticated seller report is scoped to campaigns owned by that boutique. It returns 100 links per keyset page in deterministic `(created_at DESC, id DESC)` order. `nextCursor` fetches older links; the seller can also return to newer pages, so the bound does not hide older campaigns from review or revocation. Each link returns up to 50 fit-variant rows and up to 100 purchased-boutique rows; `fitVariantsHasMore`/`fitVariantsOmitted` and `purchasedBoutiquesHasMore`/`purchasedBoutiquesOmitted` state how many aggregate rows were omitted. It shows source boutique, channel, category snapshot, raw page loads, fit counts by selected size, Checkout funnel totals, paid/confirmed orders, and aggregate purchased boutiques. It exposes neither raw codes nor buyer/order details. The source boutique is the link owner; the purchased boutique is derived from Checkout seller orders and may be different.

## Synthetic verification

Compose CI runs `product-details.mjs` to create a bilingual measured product and synthetic offers, then `social-links.mjs` to verify Turkish/English UI, keyboard disclosure, 320/768/1440px fit interactions, first-touch behavior, wrong/invalid/inactive/revoked requests, category snapshot stability, seller isolation, no-PII fields, and Promotions restart persistence. `payments.mjs` verifies quote and payment idempotency, cart/quote/payment aggregates, no conversion before capture, callback replay, and separate source/purchased boutique counts.

## Pilot boundary

All current campaigns and records are synthetic. A real pilot remains gated on permissioned product imagery, boutique onboarding and support ownership, signed payment-provider terms, agreed shipping/return and payout operations, customer fee/address disclosures, and approved privacy/retention rules. Provider comparisons or contract choices do not authorize live collection. Instagram/TikTok APIs, paid ad buying, discounts, commissions, fulfillment analytics, returns analytics, and support attribution require separate scope and operational approval.
