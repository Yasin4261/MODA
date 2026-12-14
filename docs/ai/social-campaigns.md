# Social share links and synthetic campaign attribution

PR #42 merged and closed issue [#39](https://github.com/Yasin4261/MODA/issues/39), delivering a synthetic-only vertical slice for Instagram and TikTok boutiques. It tests a mobile product link from seller setup through authenticated return, cart, quote, order, local payment capture and aggregate conversion reporting.

## Included contract

- Sellers create an opaque link for one active seller-owned offer and one channel (`instagram` or `tiktok`). The link opens the shared published product with the exact variant selected.
- Codes contain 256 random bits. The create response displays the raw code once; Promotions stores only its SHA-256 digest. The code is in a URL fragment and in POST bodies, never in the URL query, referrer, persisted log/event row, or buyer profile.
- A view is one valid product-page load event. React keeps an in-memory per-load guard for StrictMode effect replay; a full reload is another raw event. There is no cookie, visitor identifier, IP-derived identity, or uniqueness claim. The endpoint can be replayed, so views are not billable/ad-reach metrics.
- Sign-in and registration accept only same-origin relative product paths containing one valid variant UUID and optional campaign fragment. The return target travels in a fragment through verification and sign-in. Product selection remains usable if a code is malformed, expired or revoked.
- Checkout validates an active campaign code against the selected offer's variant when the cart's first add succeeds. It stores the opaque campaign ID in Checkout-owned cart, quote and order rows. The campaign ID is never in customer-facing cart/quote/order JSON; a later code cannot replace the basket's first captured campaign.
- Removing the basket's last offer clears its attribution lock, allowing the next empty basket to begin a new first-add window.
- A conversion is one Checkout order only after `status='confirmed'` and `paid_at IS NOT NULL`. Replayed capture/callback events must not increase it again.
- A seller sees only their campaign rows. Each row distinguishes its source boutique from aggregate seller-order counts by purchased boutique. These Checkout counts are not shipment or delivery status. No customer or order identifiers, raw codes, or visit-level records are returned.

## Ownership and pilot status

Promotions owns share-link digests, seller IDs, channel, exact product/variant target, revocation timestamp and the raw page-load aggregate. Checkout owns campaign IDs on carts, quotes and orders and calculates paid/confirmed conversion aggregates. Inventory confirms offer ownership/activity; Catalog confirms published product targets. PostgreSQL ownership stays local to each service; no cross-service foreign keys are added.

Everything is exercised with synthetic sellers, products, customers, orders and a provider-neutral local payment simulator. The owner chose 0% MODA commission for the first 12 months after live launch, boutique-entered shipping/tracking, return requests through MODA, and weekly settlement as a report-only simulation. These choices do not authorize real commerce. Keep the pilot synthetic until provider/merchant terms, real seller/support ownership, address and shipping fee clarity, return/fulfillment procedures, permissioned product photos, and any operational abuse protection needed before interpreting counters are in place. No real checkout, payouts, discount, commission, platform API or ad-buy path is introduced.

## Review and verification

`social-links.mjs` exercises seller isolation, first-time code visibility, digest persistence, invalid/revoked links, page-load replay protection within a render, safe account-return flow, UI localization, keyboard access and narrow/mobile/tablet/desktop widths. `payments.mjs` exercises first-touch persistence through quote/order, suppression before capture, confirmed-payment conversion, replay idempotency and purchased-boutique aggregates. CI restarts Promotions and verifies digest and counter durability.

Local prerequisites: Docker Compose, Node-based Playwright runner in `catalog-test`, seeded synthetic two-boutique fixtures, and the MFA test secret. The feature has no live dependency on Instagram or TikTok. PR #42's Compose CI run #120 passed, including the social journey and restart persistence. No live campaign or channel-demand result has been validated.

## Remaining pilot gates

1. Keep the feature synthetic until the provider, merchant, legal, operations, checkout-total and image-rights gates are complete. Use a local provider-neutral simulator meanwhile; do not implement a live provider or carrier adapter from public feature descriptions alone.
2. Recruit permissioned pilot boutiques and obtain authorized product, stock, measurement and photo data. Name the customer-support and release/recovery owners, document the fulfillment/return process, and set rollout/rollback criteria before real trading.
3. Decide whether the real pilot needs funnel metrics beyond raw page loads and paid conversions. Page loads are replayable events, not unique visitors or billable reach. Define each metric's numerator, denominator, retention and abuse controls before persisting or reporting additional events.
4. Review measured channel funnel and seller workload before paid distribution, discounts, commission or platform APIs. Preserve source-boutique and purchased-boutique seller-order counts as separate aggregates; do not present them as shipment or delivery metrics.

The real pilot remains open under issues #26 and #28. Synthetic attribution does not demonstrate that a product category is popular on Instagram or TikTok.
