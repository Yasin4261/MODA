# Open project decisions

The proposals below support planning. Treat them as assumptions until confirmed.

| Decision | Proposed starting point | Needed before |
| --- | --- | --- |
| Launch market and users | TRY is confirmed. Turkey, Turkish copy, and responsive web are the planning assumptions. | Scope and copy approval |
| Marketplace launch scope | Boutique marketplace and third-party sellers are confirmed. End-to-end purchase is the launch objective. Confirm the pilot categories, price range, participating boutiques and imagery rights. | Catalog and UX approval |
| User roles | Confirmed. Seller, Admin, and Customer. | Identity and authorization design |
| Catalog ownership | Confirmed. Admins own product pages and variants. Boutique sellers manage offers, prices, and stock on published variants. | Catalog and seller management |
| Checkout identity | Require a customer account for the initial checkout. | Authentication and checkout design |
| Commercial terms | Confirm payment provider, merchant of record, commission, payout timing and refund authority. | Payment and settlement implementation |
| Shipping and returns | Confirm seller-arranged shipping or a platform carrier integration, and who handles return costs and approvals. | Fulfillment design |
| Hosting and traffic | Confirm hosting region, budget, expected launch traffic and recovery objectives. | Production infrastructure design |
| Design inputs | Confirm logo, colors, visual references and whether checkout must support more languages. | High-fidelity UI design |

## Inputs for the first pilot

The marketplace owner should name the first boutiques and customer segment and supply representative products with licensed photos, size measurements and stock. The operations owner should describe a two-boutique delivery with fees, promised dates and a partial return. The finance owner should provide the provider sandbox, commission basis, payout trigger and refund approver before payment integration. The release owner should select hosting, recovery objectives and the person who handles an order that has been charged but cannot ship. Record each decision, owner and date here when confirmed.

## Social boutique pilot proposal, 13 December 2026

The intended sellers operate Instagram and TikTok boutiques. No launch partners, licensed photos or provider terms have been supplied. Recruit three boutiques for a two-week trial of 24 styles across trousers and everyday dresses. The 2025 national report puts clothing, footwear and accessories first by annual e-commerce turnover. In the campaign-month breakdown trousers accounted for 1.9% and dresses 1.1% of turnover. These are national spending signals. Validate actual social-channel demand through the [boutique pilot](https://github.com/Yasin4261/MODA/issues/28) using paid orders per available product visit and returns per delivered item. [Ministry summary](https://etbis.ticaret.gov.tr/tr/Post/postturkiyede-e-ticaretin-gorunumu-2025-raporu-yayimlandi-3) and [campaign-month table, p. 57](https://icticaret.ticaret.gov.tr/data/6a02ffdb269de183c0b98c02/T%C3%BCrkiye%27de%20E-Ticaretin%20G%C3%B6r%C3%BCn%C3%BCm%C3%BC%20Raporu%202025.pdf#page=57).

| Pilot choice | Validation before live trading |
| --- | --- |
| Evaluate iyzico Marketplace first, with hosted payment, one order and separate submerchant amounts. | Obtain an onboarding and pricing offer, confirm hosted checkout compatibility and test two-seller allocation and a one-line refund. [Marketplace integration](https://docs.iyzico.com/urunler/pazaryeri/pazaryeri-entegrasyonu) |
| Each boutique arranges shipping. Quote a disclosed fee once per boutique shipment group. Use TRY 60 per boutique only as a sandbox fixture. | Obtain actual carrier rates and dispatch commitments. Show both fees before confirmation. Splitting a parcel later must preserve the accepted customer total. |
| Model a 10% commission on merchandise after discounts, excluding shipping. Reverse it proportionally on returns. | Simulate 8%, 10% and 12% against actual PSP, return and support costs. Negotiate tax treatment and terms. For a TRY 1,000 item plus TRY 60 shipping, the fixture gives TRY 100 commission and TRY 960 seller allocation before other fees and tax adjustments. |
| Model weekly reconciliation of delivered eligible lines. The PSP handles fund movement under its marketplace contract. | Finance signs off on payout eligibility, reserve and dispute rules with the provider. Reconcile gross, shipping, commission, fees, refunds and net by seller. |
| Customers submit and track returns in MODA. The boutique records receipt and condition. Authorized operations staff initiate and monitor the refund. | Model withdrawal notices separately from inspection and disputes. Capture notice time and surface deadlines. Before release, map who owes each repayment and when under applicable rules and the collection agreement. [Ministry distance-sales guidance](https://tuketici.ticaret.gov.tr/yayinlar/tuketici-bilgi-rehberi/mesafeli-sozlesmeler-hakkinda-bilgilendirme) |

## Financial launch decisions for issue #18

These are planning proposals for the social-boutique pilot, not approved commercial or legal terms. The named roles below are accountable roles; the marketplace owner still needs to assign people and record approval. Keep #18 open until each row is approved or explicitly deferred by its owner. Do not turn the proposed percentages, fees, refund roles, or provider into production behavior.

| Decision | Proposed pilot starting point | Accountable owner to assign | Status and evidence needed |
| --- | --- | --- | --- |
| Provider and merchant of record | Evaluate a hosted iyzico Marketplace sandbox; leave the contracting merchant-of-record model unresolved until onboarding terms are reviewed. | Marketplace owner and Finance | Open. Confirm provider agreement, submerchant flow, fund custody, charge/refund responsibility, pricing, and test credentials. |
| Delivery | Each boutique arranges its parcel; quote a separate fee per seller group. Keep TRY 60 as a test fixture only. | Operations | Open. Collect actual carrier rates, dispatch promises, free-shipping rules, and return-cost ownership. |
| Commission | Simulate 8%, 10%, and 12% of merchandise after discounts, excluding delivery; reverse the same basis proportionally for returned lines. | Finance | Open. Compare PSP, tax, support, return, and dispute costs; approve rate, rounding, eligibility, and tax treatment. |
| Payouts | Reconcile delivered, return-eligible seller lines weekly as a simulation. | Finance and Operations | Open. Obtain provider settlement terms and approve reserves, payout eligibility, holds, and release authority. |
| Returns and refunds | Customer requests a return in MODA; the boutique records receipt and condition; an explicitly authorized operations role initiates an approved provider refund. | Operations, Finance, and Support | Open. Approve partial-return policy, deadlines, legal responsibility, dispute handling, and the refund approver's finite capability. |
| Reconciliation | Reconcile provider events and seller allocations at least weekly; make callbacks signed, deduplicated, and idempotent. | Finance and Engineering | Open. Confirm the provider's event guarantees, settlement reports, mismatch owner, and recovery procedure. |

No decision above grants an admin permission or authorizes a live charge. The first financial implementation remains gated by issue #18 and must follow the provider contract and legal review.
