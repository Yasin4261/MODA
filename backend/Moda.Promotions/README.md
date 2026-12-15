# MODA Promotions

Promotions owns the synthetic social share-link slice for issues [#39](https://github.com/Yasin4261/MODA/issues/39) and [#46](https://github.com/Yasin4261/MODA/issues/46). The service stores seller-owned Instagram/TikTok links, raw page-load totals, revocation state, the Catalog category snapshot, fit interaction totals grouped by selected Catalog variant, and seller-scoped Checkout summaries. It does not implement discounts, ad buying, commission, or a live marketplace campaign.

## Ownership and dependencies

Promotions owns `share_links` and `campaign_fit_aggregates` in its own PostgreSQL database. It has no cross-service foreign keys. Its ports read active seller offers from Inventory, published product/category/variant targets from Catalog, and funnel aggregates from Checkout. It does not write any of those services' data. Fit aggregation is one row per campaign and selected variant, with no interaction receipt, visit profile, or unique-customer estimate.

The service runs internally on port `8080`. Compose exposes only the API gateway and storefront. Set a distinct `PROMOTIONS_PASSWORD` for the Promotions database, `PROMOTIONS_KEY` for service-to-service calls, and `CHECKOUT_PROMOTIONS_KEY` for the narrow Checkout aggregate read. Outside Development, both service keys must be at least 32 bytes and cannot use local defaults; the Checkout Promotions key must also differ from Checkout's general service key. Development defaults in Compose are synthetic-only.

## Link lifecycle

1. A signed-in seller creates a link for one of their active offers and selects Instagram or TikTok. Promotions verifies offer ownership with Inventory and verifies an active variant under a published product with Catalog. It snapshots the stable Catalog category ID and Turkish category label on the link.
2. Promotions generates 256 cryptographically random bits, returns the base64url code once, and persists only its 32-byte SHA-256 digest. The gateway formats the share URL as `/products/{slug}?variant={uuid}#campaign={code}`. The code is in a URL fragment, not the HTTP request path or query.
3. The product view effect submits `{ code, slug, variantId }` in a same-origin POST body. The browser and gateway send `Referrer-Policy: no-referrer`; no cookie or visitor ID participates. A SHA digest, exact target and active Inventory offer are required to increment the raw aggregate page-load counter.
4. Checkout resolves a valid code against the offer's variant on the customer's first successful add to cart. It stores only the campaign ID and propagates it through immutable quote/order rows. Invalid/revoked codes do not block shopping; later codes cannot replace the basket's first-add attribution.
5. Selecting a size and opening the accessible measurement guide submits `{ code, slug, linkVariantId, selectedVariantId }`. Promotions validates the link, active offer, product and selected Catalog variant, then increments raw, replayable counters grouped by selected variant. Catalog category reclassification changes the product's stable `category_id` at the same transaction as the published Turkish category change; an existing campaign retains its category snapshot.
6. Promotions reads funnel data only from Checkout's aggregate endpoint. Checkout counts successful first-touch cart capture, newly created quotes, idempotent payment attempt outcomes, and orders that are both confirmed and paid. Reports are limited to the campaign owner's links and aggregate seller-order counts by purchased boutique; they do not report shipment or delivery status. Reports contain no buyer, cart, or order identity and do not calculate rates from raw page loads.

The count is intentionally a **raw page-load event**, not a unique-person estimate. A caller can replay the anonymous view endpoint, so these counters are suitable for synthetic rehearsal and must not be used to bill advertisers, calculate commissions, or claim campaign reach.

## Internal contracts

The API gateway exposes seller-scoped `GET/POST /api/v1/seller/share-links`, `POST /api/v1/seller/share-links/{id}/revoke`, and anonymous `POST /api/v1/share-links/views`, `/api/v1/share-links/interactions/size-selection`, and `/api/v1/share-links/interactions/measurement-guide-open`. Promotions routes are internal and require `X-Service-Key`; all mutations also require `X-Moda-Request: 1`. The service applies `Cache-Control: no-store` to internal responses.

Seller report reads use keyset pagination with 100 links per page in deterministic `created_at DESC, id DESC` order. `nextCursor` fetches older links; the UI also offers a newer-page path so every campaign remains reachable and revocable. Each link report bounds fit aggregates to 50 variant rows and purchased-boutique aggregates to 100 rows, and returns explicit omitted counts/flags. Checkout campaign lookups remain chunked at 500 IDs.

Checkout calls `POST /internal/v1/share-links/resolve` with a code and variant through its Promotions port. Promotions queries active Inventory/Catalog ports before link creation. Seller reports query `POST /internal/v1/campaign-conversions` in Checkout with `X-Moda-Checkout-Promotions-Key`; this key is separate from `X-Service-Key`. The aggregate reader accepts at most 500 distinct campaign IDs.

## Local verification

The Compose `catalog-test` image includes `product-details.mjs`, `social-links.mjs`, and `payments.mjs`. Run the product-details fixture first because it creates bilingual measured variants and synthetic offers used by the social journey. CI runs these synthetic journeys and restarts Promotions to verify that seller reports, code digests, category snapshots and page-load/fit aggregates survive service restart. Run the full workflow from the repository root with:

```sh
docker compose config --quiet
docker compose up --build --wait
docker compose run --rm --entrypoint node catalog-test product-details.mjs
docker compose run --rm --entrypoint node catalog-test social-links.mjs
docker compose run --rm --entrypoint node catalog-test payments.mjs
```

The social journey checks Turkish/English UI, keyboard use, fit interactions at 320/768/1440px, one-time code disclosure, hash-only URLs, safe registration/sign-in return paths, wrong/invalid/inactive/revoked interactions, seller isolation, stable category snapshots, restart persistence, and no-PII reports. The payment journey checks quote/order/attempt idempotency, cart-to-order persistence, first-touch retention, no conversion before capture, payment/callback replay, and aggregate cart/quote/payment/order and purchased-boutique seller-order counts.

## Pilot gates

Keep a real pilot disabled. Before external use, complete payment provider and merchant terms, real boutique onboarding and support ownership, agreed delivery/return/settlement operations, checkout fee/address disclosures, and permissioned product imagery. Add abuse controls and explicitly decide whether page-load totals should stay raw events or be replaced with a consented/defined measurement method before using them for business decisions. Do not add Instagram/TikTok APIs, paid advertising, discounts or commission without a separate product and compliance review.
