# MODA Promotions

Promotions owns the synthetic social share-link slice for issue [#39](https://github.com/Yasin4261/MODA/issues/39). The service stores seller-owned Instagram/TikTok links, raw aggregate page-load counts, revocation state, and seller-scoped paid-order summaries. It does not implement discounts, ad buying, commission, or a live marketplace campaign.

## Ownership and dependencies

Promotions owns `share_links` in its own PostgreSQL database. It has no cross-service foreign keys. Its ports read active seller offers from Inventory, published product slugs from Catalog, and confirmed conversion aggregates from Checkout. It does not write any of those services' data.

The service runs internally on port `8080`. Compose exposes only the API gateway and storefront. Set a distinct `PROMOTIONS_PASSWORD` for the Promotions database, `PROMOTIONS_KEY` for service-to-service calls, and `CHECKOUT_PROMOTIONS_KEY` for the narrow Checkout aggregate read. Outside Development, both service keys must be at least 32 bytes and cannot use local defaults; the Checkout Promotions key must also differ from Checkout's general service key. Development defaults in Compose are synthetic-only.

## Link lifecycle

1. A signed-in seller creates a link for one of their active offers and selects Instagram or TikTok. Promotions verifies offer ownership with Inventory and verifies an active variant under a published product with Catalog.
2. Promotions generates 256 cryptographically random bits, returns the base64url code once, and persists only its 32-byte SHA-256 digest. The gateway formats the share URL as `/products/{slug}?variant={uuid}#campaign={code}`. The code is in a URL fragment, not the HTTP request path or query.
3. The product view effect submits `{ code, slug, variantId }` in a same-origin POST body. The browser and gateway send `Referrer-Policy: no-referrer`; no cookie or visitor ID participates. A SHA digest and exact target match atomically increment the raw aggregate counter only while the link is active.
4. Checkout resolves a valid code against the offer's variant on the customer's first successful add to cart. It stores only the campaign ID and propagates it through immutable quote/order rows. Invalid/revoked codes do not block shopping; later codes cannot replace the basket's first-add attribution.
5. Promotions reads conversion data only from Checkout's aggregate endpoint. Checkout counts only orders that are both confirmed and paid. Reports are limited to the campaign owner's links and aggregate seller-order counts by purchased boutique; they do not report shipment or delivery status. Reports contain no buyer, cart, or order identity.

The count is intentionally a **raw page-load event**, not a unique-person estimate. A caller can replay the anonymous view endpoint, so these counters are suitable for synthetic rehearsal and must not be used to bill advertisers, calculate commissions, or claim campaign reach.

## Internal contracts

The API gateway exposes seller-scoped `GET/POST /api/v1/seller/share-links`, `POST /api/v1/seller/share-links/{id}/revoke`, and anonymous `POST /api/v1/share-links/views`. Promotions routes are internal and require `X-Service-Key`; all mutations also require `X-Moda-Request: 1`. The service applies `Cache-Control: no-store` to internal responses.

Checkout calls `POST /internal/v1/share-links/resolve` with a code and variant through its Promotions port. Promotions queries active Inventory/Catalog ports before link creation. Seller reports query `POST /internal/v1/campaign-conversions` in Checkout with `X-Moda-Checkout-Promotions-Key`; this key is separate from `X-Service-Key`. The aggregate reader accepts at most 500 distinct campaign IDs.

## Local verification

The Compose `catalog-test` image includes `social-links.mjs` and `payments.mjs`. CI runs both synthetic journeys and restarts Promotions to verify that seller reports, code digests and aggregate counts survive service restart. Run the full workflow from the repository root with:

```sh
docker compose config --quiet
docker compose up --build --wait
docker compose run --rm --entrypoint node catalog-test social-links.mjs
docker compose run --rm --entrypoint node catalog-test payments.mjs
```

The social journey checks Turkish/English UI, keyboard use, 320/768/1440px layouts, one-time code disclosure, hash-only URLs, safe registration/sign-in return paths, invalid/revoked links, seller isolation, raw event counts, and no-PII reports. The payment journey checks cart-to-order persistence, first-touch retention, no conversion before capture, payment/callback replay, and aggregate purchased-boutique seller-order counts.

## Pilot gates

Keep a real pilot disabled. Before external use, complete payment provider and merchant terms, real boutique onboarding and support ownership, agreed delivery/return/settlement operations, checkout fee/address disclosures, and permissioned product imagery. Add abuse controls and explicitly decide whether page-load totals should stay raw events or be replaced with a consented/defined measurement method before using them for business decisions. Do not add Instagram/TikTok APIs, paid advertising, discounts or commission without a separate product and compliance review.
