# Social share links and synthetic campaign attribution

Issue [#39](https://github.com/Yasin4261/MODA/issues/39) delivers a synthetic-only vertical slice for Instagram and TikTok boutiques. It tests a mobile product link from seller setup through authenticated return, cart, quote, order, local payment capture and aggregate conversion reporting.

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

Everything is exercised with synthetic sellers, products, customers, orders and a local payment simulator. This does not authorize a real boutique pilot. Keep external commerce gated on provider/merchant terms, real seller/support ownership, address and shipping fee clarity, return/fulfillment procedures, permissioned product photos, and any operational abuse protection needed before interpreting counters. No real checkout, payouts, discount, commission, platform API or ad-buy path is introduced.

## Review and verification

`social-links.mjs` exercises seller isolation, first-time code visibility, digest persistence, invalid/revoked links, page-load replay protection within a render, safe account-return flow, UI localization, keyboard access and narrow/mobile/tablet/desktop widths. `payments.mjs` exercises first-touch persistence through quote/order, suppression before capture, confirmed-payment conversion, replay idempotency and purchased-boutique aggregates. CI restarts Promotions and verifies digest and counter durability.

Local prerequisites: Docker Compose, Node-based Playwright runner in `catalog-test`, seeded synthetic two-boutique fixtures, and the MFA test secret. The feature branch has no live dependency on Instagram or TikTok. When this pull request is based on the merge of PR #40, first rerun the complete Compose CI suite on the merged baseline; then handle any integration conflict with #40 in a focused follow-up before considering a pilot gate.

## Next milestones after PR #40 merges

1. Rebase the social-link pull request onto the merged `main` and resolve the shared `compose.yaml` and storefront files by preserving both issues' independently owned routes and tests. Run the whole Compose smoke and browser suite from fresh volumes.
2. Keep this feature synthetic until the already tracked payment/provider, operations, checkout-total and image-rights gates are complete. Request provider proposals and confirm operational ownership rather than hardcoding a live provider or carrier.
3. Recruit permissioned pilot boutiques and product assets only after those gates. Record a separate pilot decision with customer support owner, fulfillment/return process, counter semantics and rollout/rollback date.
4. Review observed channel funnel and seller workload before adding paid distribution, discounts, commission or platform APIs. Preserve source-boutique and purchased-boutique seller-order counts as separate aggregates; do not present them as shipment or delivery metrics.

Do not edit the release roadmap while PR #40 owns that file. Add this feature to a subsequent roadmap update after the competing PR has merged.
