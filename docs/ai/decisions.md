# Open project decisions

The proposals below support planning. Treat them as assumptions until confirmed; the dated entries below are owner decisions. The market and channel strategy is in [competitive-position.md](competitive-position.md).

## Marketplace positioning, 18 December 2026

The marketplace owner confirmed a shopping marketplace comparable in experience to Trendyol or Hepsiburada, with boutiques as the only seller type. Prioritize browsing, search, product discovery, checkout and order tracking. Comparing offers for identical products is outside the current product priorities. Existing catalog and seller ownership rules remain in place.

| Decision | Proposed starting point | Needed before |
| --- | --- | --- |
| Launch market and users | TRY is confirmed. Turkey, Turkish copy, and responsive web are the planning assumptions. | Scope and copy approval |
| Marketplace launch scope | Boutique marketplace and third-party sellers are confirmed. End-to-end purchase is the launch objective. Confirm the pilot categories, price range, participating boutiques and imagery rights. | Catalog and UX approval |
| Initial Admin release boundary | Limit Admin operations to synthetic marketplace records and the already-scoped, audited capabilities. Exclude live money movement and real-pilot case handling. | Owner confirmed on 15 December 2026: use synthetic test data and keep the real pilot open. Issues #16, #18, #26, and #28 remain open for later live gates; their work is deferred from this initial Admin release. |
| User roles | Confirmed. Seller, Admin, and Customer. | Identity and authorization design |
| Catalog ownership | Confirmed. Admins own product pages and variants. Boutique sellers manage offers, prices, and stock on published variants. | Catalog and seller management |
| Checkout identity | Require a customer account for the initial checkout. | Authentication and checkout design |
| Commercial terms | Platform commission is 0% for the first 12 months from live launch, per owner decision on 14 December 2026. Provider fees, merchant of record, payout timing and refund authority remain open. | Payment and settlement implementation |
| Shipping and returns | Synthetic pilot: each boutique ships and enters tracking; customers submit return requests through MODA; weekly payout is simulated only. Actual delivery charges, carrier/return costs and legal case handling remain open. | Fulfillment design |
| Hosting and traffic | Confirm hosting region, budget, expected launch traffic and recovery objectives. | Production infrastructure design |
| Lost MFA verification policy | Require an existing phone callback, in-person ID review, or pre-incident account/business-record check, plus a confirmed-email one-time code. Keep only case/evidence references and method; never store ID copies. | Marketplace owner must approve the permitted manual checks, evidence reference format, audit retention and support escalation before production recovery is enabled. |
| Design inputs | Editorial is selected for the next logo-design round as of 15 December 2026. Final logo, palette, typeface/license, trademark clearance, and checkout language needs remain open. | High-fidelity UI design and external brand release |

## Brand direction, 15 December 2026

The marketplace owner selected the Editorial direction for the next MODA logo-design round. The storefront now uses the [editorial SVG](../../marketing/brand/moda-editorial.svg) from the brand source. Final brand approval and trademark clearance remain open. See the [brand direction and preliminary trademark screening](../../marketing/brand/README.md) for the scope and findings.

## Inputs for the first pilot

The marketplace owner chose synthetic boutiques, products, customers, addresses, measurements and image fixtures for development and test data on 14 December 2026. The real pilot remains open. Before it starts, name the boutiques, customer segment and support owner, and obtain permission for representative photos and real stock/measurement data. The operations owner should describe a two-boutique delivery with fees, promised dates and a partial return. Before any live-provider integration, Finance must obtain provider sandbox access and agree payout timing and refund authority. Formal quote requests have not been sent: they need the company's legal name and website, an application contact, estimated monthly order volume, and average basket value. The release owner should select hosting, recovery objectives and the person who handles an order that has been charged but cannot ship. Record each decision, owner and date here when confirmed.

## Social boutique pilot proposal, 13 December 2026

The intended sellers operate Instagram and TikTok boutiques. No launch partners, licensed photos or provider terms have been supplied. Use synthetic fixtures for software rehearsal; keep the proposed three-boutique, two-week trial of 24 styles across trousers and everyday dresses open until partners and image rights are confirmed. The 2025 national report puts clothing, footwear and accessories first by annual e-commerce turnover. In the campaign-month breakdown trousers accounted for 1.9% and dresses 1.1% of turnover. These are national spending signals. Validate actual social-channel demand through the [boutique pilot](https://github.com/Yasin4261/MODA/issues/28) using paid orders per available product visit and returns per delivered item. [Ministry summary](https://etbis.ticaret.gov.tr/tr/Post/postturkiyede-e-ticaretin-gorunumu-2025-raporu-yayimlandi-3) and [campaign-month table, p. 57](https://icticaret.ticaret.gov.tr/data/6a02ffdb269de183c0b98c02/T%C3%BCrkiye%27de%20E-Ticaretin%20G%C3%B6r%C3%BCn%C3%BCm%C3%BC%20Raporu%202025.pdf#page=57).

| Pilot choice | Validation before live trading |
| --- | --- |
| Compare iyzico Marketplace, PayTR Pazaryeri and ZiraatPay offers; use a local sandbox meanwhile. | Owner confirmed this on 14 December 2026. Get comparable eligibility and pricing offers, test credentials, and confirmation of hosted checkout, multi-seller allocation and partial refunds before a live provider choice. |
| Each boutique arranges its shipment and enters tracking. Quote one disclosed fee per boutique shipment group; use TRY 60 only as a synthetic fixture. | Owner confirmed this model for testing on 14 December 2026. Obtain real rates, dispatch commitments, free-shipping rules and return-carrier terms before live checkout. |
| MODA platform commission is 0% for the first 12 months from live launch. | Owner confirmed this on 14 December 2026. Keep provider processing fees separate. Compare 8%, 10% and 12% only as post-year-one scenarios against actual PSP, return and support costs; they are not future commitments. |
| Simulate weekly reconciliation; do not release seller funds in the local sandbox. | Owner confirmed simulation-only on 14 December 2026. Before live payouts, Finance and Operations must approve eligibility, reserves, cadence, holds and release authority with the provider. |
| Customers submit return/withdrawal requests through MODA; boutiques record receipt and condition; an authorized Support/Operations role handles the case and provider action. | Owner confirmed this workflow for planning on 14 December 2026. Confirm statutory deadlines, return costs, exceptions, disputes and refund authority with counsel and the selected provider. [Ministry distance-sales guidance](https://tuketici.ticaret.gov.tr/yayinlar/tuketici-bilgi-rehberi/mesafeli-sozlesmeler-hakkinda-bilgilendirme) |

## Financial launch decisions for issue #18

On 14 December 2026, the owner confirmed 0% MODA commission for the first 12 months from live launch, a provider-neutral local simulator for rehearsal, boutique-managed shipping and tracking, return requests through MODA, and weekly settlement as a report-only simulation with no funds transferred. Provider contracts and the remaining commercial/legal terms below are not approved. The named roles are accountable roles; the marketplace owner still needs to assign people and record approval. Keep #18 open until each live-launch decision is approved or explicitly deferred by its owner. Do not turn proposed fees, refund roles or provider options into production behavior.

The marketplace owner confirmed a **0% MODA platform commission for the first 12 months from live launch** on 14 December 2026. This does not waive the payment provider's processing fees, taxes, or other contractual charges. The post-year-one commission is undecided; 8%, 10%, and 12% remain scenario inputs only, not future commitments.

| Decision | Proposed pilot starting point | Accountable owner to assign | Status and evidence needed |
| --- | --- | --- | --- |
| Provider and merchant of record | Compare iyzico Marketplace, PayTR Pazaryeri, and ZiraatPay. Use a provider-neutral local sandbox until a live provider is selected. Prefer hosted checkout if it supports multi-seller allocation, signed callbacks and refunds. | Marketplace owner and Finance | Comparison and local sandbox approved on 14 December 2026. Provider, eligibility, fees, settlement, refund and dispute terms remain open pending written offers and legal/accounting review. |
| Merchant and contract model | Option A: each boutique is the seller and MODA provides marketplace services. Option B: MODA sells to the customer and buys from boutiques. Option C: a provider-managed marketplace flow registers each boutique as a submerchant. | Marketplace owner, Finance and legal counsel | Open. Decide who invoices, collects, is responsible for customer claims and bears chargebacks under the actual agreements. |
| Delivery | Option A: each boutique ships and enters tracking, with one disclosed charge per boutique group. Option B: MODA negotiates carrier rates and supplies labels while boutiques still dispatch. Option C: MODA consolidates parcels, adding warehouse and handling work. | Operations | Option A confirmed for synthetic testing on 14 December 2026. Replace TRY 60 fixtures with actual rates and dispatch promises before live checkout; return-carrier costs remain open. |
| Commission | 0% MODA commission for the first 12 months from live launch. Test 8%, 10%, and 12% only as post-year-one sensitivity scenarios, against provider, tax, support, return and dispute costs. | Marketplace owner and Finance | First-year rate approved. Define the start date in the seller agreement; revisit the next-year rate before the first year ends. Provider processing fees remain separate. |
| Payouts | Option A: provider releases after payment capture. Option B: provider releases after delivery and the agreed return eligibility milestone. Option C: weekly eligible-line reconciliation with an explicitly approved reserve/hold rule. | Finance and Operations | Weekly reconciliation is approved for synthetic testing only; no funds are released. Choose a real release point and cadence only after provider terms, legal duties and cash-flow impact are reviewed. |
| Returns and refunds | Customer submits a return or withdrawal notice through MODA; the boutique records receipt and condition; an authorized Support/Operations role handles the case and any provider action. | Operations, Finance, Support and legal counsel | Workflow agreed for planning. Define partial-line transitions, legal deadlines, return shipping, evidence, disputes and refund capability. Do not make seller approval a gate for a statutory right. |
| Reconciliation | Reconcile provider events and seller allocations at least weekly; make callbacks signed, deduplicated, and idempotent. | Finance and Engineering | Open. Confirm the provider's event guarantees, settlement reports, mismatch owner, and recovery procedure. |

### Payment exception and migration gates

The local simulator records a late capture after a failed attempt as `reconciliation_required` and blocks further attempts for that order. It deliberately does not mark the order paid or consume stock. There is no in-product refund or reconciliation resolution yet; keep live provider callbacks and live charging disabled until an authorized, audited recovery and reversal workflow is approved under #18.

Checkout rechecks boutique status before creating an attempt and before confirming its capture. Because Identity and Checkout own separate databases, those checks are not atomic with a simultaneous suspension; reconcile in-flight orders before any live-charge launch. A suspension after an order is already confirmed still needs an Operations policy for delivery, reassignment, and any provider action; the system does not automate those decisions.

Checkout re-reads the customer's current address version before writing an order, but Identity and Checkout do not share a transaction. A simultaneous address edit can overlap that check and the Checkout write; the order keeps the immutable address snapshot from its quote. Define and test the accepted ordering for a quote and address edit before live charging. PR #35 added a global-grant, case-audited, read-only Admin queue for synthetic return requests. It does not assign or decide cases or issue refunds. Production return handling and real-pilot operations remain gated under #26 and #28; live financial actions remain gated under #16 and #18. These gates are deferred from the initial synthetic Admin release.

Migration `003_customer_scoped_payment_idempotency.sql` checks for existing duplicate `(customer_id, idempotency_key)` pairs before creating its unique index. If it finds any, startup fails with a count and hint rather than deleting or rewriting payment history. Review the affected attempts and provider events, resolve each key collision explicitly, then retry the migration.

### Provider comparison to request

This is a public-feature comparison, not a negotiated quote. The official provider pages were rechecked on 15 December 2026. They do not establish MODA's eligibility, contractual fees, exact transfer timing, merchant-of-record, or service-level commitments. On 18 December 2026, PayTR replied that test stores currently cannot process transactions. It directed MODA to the [merchant application](https://www.paytr.com/uye-isyeri-olun) for a store suited to its business model and indicated that pre-live-mode transactions could follow. The reply does not confirm eligibility, pricing, or marketplace test capabilities. No formal quote request or merchant application has been submitted. The marketplace owner's legal entity, production website, application contact, estimated monthly volume, and average basket value are still unavailable. Track the response and application separately in [issue #77](https://github.com/Yasin4261/MODA/issues/77).

| Provider | Current public marketplace information | Terms MODA must get in writing |
| --- | --- | --- |
| iyzico | Marketplace collection and separate seller/platform payouts. Public documentation lists individual, sole-proprietor, and limited/joint-stock seller forms; it says submerchants do not pay separate access or integration fees. Seller details are created through the marketplace onboarding flow. | The total processing fee that applies when MODA's platform commission is 0%; any fixed or minimum fees; payout approval and timing; fee treatment on cancellation, partial refund and chargeback; seller eligibility/KYC; hosted checkout; sandbox credentials; and merchant-of-record responsibilities. |
| PayTR | One marketplace integration, seller-level commission allocation, multi-seller baskets and partial refunds. Its public FAQ says the transaction commission varies by sector and monthly turnover, and claims no separate seller commission, setup/integration charge, or monthly/yearly fixed fee. It also says no commission is retained for refunds and that cancelled transaction commission is returned. Public materials describe payout timing differently: the product page mentions transfer after delivery, while the developer guide documents a platform-initiated transfer request. | A written MODA quote, how the single provider fee works when MODA commission is 0%, whether public refund claims apply to partial refunds and the marketplace contract, exact funds flow/hold/transfer trigger, seller onboarding, callback and transfer reversal behavior, hosted checkout, sandbox credentials, and merchant-of-record responsibilities. |
| ZiraatPay | A three-party marketplace with redirected payment, seller-specific commission and value-date settings, and the platform choosing when its and sellers' proceeds are sent. The general POS FAQ says POS application/membership fees are absent and that rates depend on volume, turnover, and value date; confirm whether those terms apply to the marketplace product. It says a POS applicant's website should be sales-ready, use SSL, and publish service, distance-sales, and contact information. Its website-free option is described as Link payment; that does not establish marketplace eligibility without a website. | Marketplace-specific eligibility and onboarding; all transaction, transfer, fixed, and refund fees; who bears the provider fee when MODA commission is 0%; exact payout/hold/value-date controls; partial refunds and signed callback behavior; sandbox credentials; and merchant-of-record responsibilities. |

### Quote intake and comparison sheet

The owner's instruction to request offers is recorded. Prepare comparable applications once the owner supplies the missing fields; public pricing is not a substitute for an offer. PayTR's initial form asks for an authorized person's name, email, website, and telephone. iyzico asks marketplace applicants to explain the company and business model. ZiraatPay's POS FAQ lists a sales-ready SSL website and published service, distance-sales, and contact information; marketplace-specific eligibility must be confirmed.

| Input or offer term | Value/status |
| --- | --- |
| Legal entity name and country | Awaiting owner |
| Production website/domain and SSL | Awaiting owner; local Compose URL is not a public application website |
| Authorized contact name, email, and phone | Awaiting owner |
| Estimated monthly transaction count and gross sales in TRY | Awaiting owner; an estimate/range is acceptable |
| Average basket value in TRY | Awaiting owner; an estimate/range is acceptable |
| First-year MODA marketplace commission | 0% for the first 12 months after live launch (owner-approved) |
| Provider fee bearer under the 0% MODA commission model | Open; request both platform-paid and seller-paid terms where supported |
| Provider's total effective fee, including fixed/minimum and installment costs | Pending written offers |
| Funds flow, payout trigger, schedule, reserves/holds, and returned transfers | Pending written offers and contract review |
| Full/partial refund and cancellation fee treatment | Pending written offers and sandbox evidence |
| Seller legal forms, onboarding/KYC, required documents, and support | Pending written offers |
| Hosted checkout, callback signature/replay rules, reconciliation reports, and sandbox access | Pending technical confirmation and credentials |

### Provider fee allocation during the 0% commission period

The owner's 0% MODA commission decision does not determine who bears the payment provider's processing charges. This remains open for the seller agreement and provider quote. Compare these alternatives:

| Alternative | Effect to compare |
| --- | --- |
| MODA absorbs processing fees | Simplest seller and buyer price story, but the platform funds the cost during a zero-commission period. Model a monthly cap and total pilot budget. |
| Deduct provider fees from boutique proceeds | Keeps MODA's platform commission at 0%, but reduces boutique net proceeds. Disclose the exact basis and refund/chargeback treatment in seller terms. |
| Split, cap, or temporarily subsidize fees | May help early sellers while controlling platform cost; confirm whether each provider can contractually support it and how accounting will report it. |
| Add a buyer-facing payment fee | Could recover cost at checkout, but creates a new disclosed price component and may reduce conversion. Do not use without legal and customer research. |

Ask each provider to quote both platform-paid and seller-paid cases where available. Keep the buyer-facing fee out of the initial pilot assumption. Do not implement any fee allocation until the owner approves a written provider offer and matching seller terms. Merchant model, payout timing, return/refund authority and post-year-one commission alternatives are already listed in the financial decision table above; they remain proposals, not approved terms.

Sources: [iyzico Marketplace](https://docs.iyzico.com/urunler/pazaryeri), [iyzico marketplace integration](https://docs.iyzico.com/urunler/pazaryeri/pazaryeri-entegrasyonu), [PayTR Marketplace](https://www.paytr.com/pazaryeri-cozumu), [PayTR platform transfer API](https://dev.paytr.com/platform-transfer-talebi), [ZiraatPay Marketplace](https://www.ziraatpay.com.tr/pos/pos-urunleri/pazaryeri-cozumu), and [ZiraatPay POS FAQ](https://www.ziraatpay.com.tr/sss-zp/Sayfalar/pos.aspx). Public product pages are marketing/technical descriptions, not contractual pricing; reconfirm with each provider before selecting or implementing a live adapter.

The consumer-facing return process must accept notices through the platform and account for the applicable legal deadlines. The Ministry's current guide says the withdrawal period is generally 14 days and sets refund timing and return-shipping conditions; have counsel validate the exact policy, exceptions and MODA's role before checkout copy or automation is finalized. See the [Ministry distance-sales guidance](https://tuketici.ticaret.gov.tr/yayinlar/tuketici-bilgi-rehberi/mesafeli-sozlesmeler-hakkinda-bilgilendirme).

No decision above grants an admin permission or authorizes a live charge. Any live-provider integration or financial mutation remains gated by issue #18 and must follow the provider contract and legal review.
