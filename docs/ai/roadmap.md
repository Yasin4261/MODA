# MODA launch roadmap

## Last release-candidate baseline

The previous release candidate is `v0.1.0-rc.4` on `main` (`9352875`, PR #2). At that revision, Catalog publishing, bilingual search, Identity approval and MFA, Inventory offer ownership, and Checkout cart, quote and timed stock holds had implementations and Compose journeys. The customer journey ended at a reservation. A successful hold was not evidence of collection, shipment or settlement. The reviewed RC was not ready for live trading while payment, delivery, return and settlement gates remained open.

## Assessment of that baseline

- **Marketplace foundation.** The Catalog product and variant remain stable while each boutique owns its offer. In the local Compose catalog, the same Canvas Tote variant returned separate offers of TRY 649.90 and TRY 699.90. This gives shoppers a concrete reason to compare boutiques on one page.
- **Stock correctness.** The repository has a PostgreSQL-backed reservation flow and browser tests for repeat submission, stock contention and expiry. Its customer-facing order state still describes a hold. There is no Payments or Fulfillment service in the reviewed Compose stack.
- **Product confidence.** At the reviewed revision, the public product type contains names, categories, variant labels, offers and images. The detail renderer uses only the first image, and the catalog exposes a text search. There is no structured measurement guide, material description, delivery estimate or returns summary in that type. These gaps matter most when a shopper must choose between two similar offers.
- **Release confidence.** The catalog, identity, admin and reservation journeys provide a regression baseline. A green catalog journey cannot establish that money and inventory reconcile. Add the provider sandbox and a partial-return rehearsal before accepting a live order.

## What to build in order

| Gate | Deliverable and owner | Evidence required |
| --- | --- | --- |
| Product decision, parallel with checkout design | Storefront and Catalog improve [offer comparison](https://github.com/Yasin4261/MODA/issues/20), [photo browsing](https://github.com/Yasin4261/MODA/issues/21), [product color and measurements](https://github.com/Yasin4261/MODA/issues/27) and [filtered discovery](https://github.com/Yasin4261/MODA/issues/25). | A mobile shopper finds an available size within budget, inspects photos and adds the intended boutique's offer. Preserve cart and seller workflows. |
| Checkout contract | Use the [payment contract](payment-milestone.md) to agree on [order totals and state transitions](https://github.com/Yasin4261/MODA/issues/22). Product owner supplies the shipping model and payments owner confirms collection and refund authority. | Two boutiques, separate delivery fees, stable order snapshots and an explicit outcome for a late payment. |
| Paid sandbox order | Payments and Checkout deliver [provider integration](https://github.com/Yasin4261/MODA/issues/23) after the contract and commercial decisions. | Replay a confirmation, restart the worker and reconcile provider totals against one paid order and its consumed stock. |
| Fulfillment and accounting | Operations, Inventory and Finance deliver [seller shipments, returns and settlement](https://github.com/Yasin4261/MODA/issues/24). | One seller ships while the other remains pending. A partial return updates the customer refund and only the relevant seller balance. |
| Launch rehearsal | Release owner runs the [two-boutique pilot](https://github.com/Yasin4261/MODA/issues/26) on staging with the support owner. | Compare order, stock, provider and ledger balances after an interrupted purchase and partial refund. Verify restore, alert ownership and customer-visible status before live payments. |

Favorites, recommendations and campaigns follow the pilot. Prioritize them using observed abandonment and support reasons. Record setup and business-rule evidence on the relevant PR. See the [UX plan](ui-ux.md), [decision register](decisions.md) and [delivery checks](delivery.md).
