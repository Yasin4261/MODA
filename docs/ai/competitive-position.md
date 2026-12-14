# Social-boutique competitive position

Last reviewed: 14 December 2026. This is a product strategy for the first MODA pilot, not a claim that social traffic guarantees product demand.

## Market shape

- Trendyol's 2025 sustainability report describes more than 40 million active customers and over 40 million products, with a large logistics operation. MODA should not try to beat that breadth, delivery network, or advertising budget in its first release. Compete on a smaller, more specific job: help a buyer who found a Turkish Instagram/TikTok boutique product verify its size, compare the same model across boutiques, and complete a clear order from one shareable product page. See [Trendyol's 2025 report](https://cdn.dsmcdn.com/corpcomm/2025%20Sustainability%20Report.pdf#page=8).
- TikTok's June 2026 Shop help page describes in-app shopping from videos, LIVE and Showcase, but its availability list does not include Türkiye. TikTok Business Center account creation and verified business tools do include Türkiye, and those tools include Link-in-Bio. Treat TikTok content and ads as acquisition; route the shopper to a MODA product link for checkout. Recheck country and feature eligibility before campaign launch because the platform changes its list. See [TikTok Shop availability](https://ads.tiktok.com/resources/help/article/tiktok-shopping-and-showcase?lang=en), [Business Center countries](https://ads.tiktok.com/resources/help/article/business-center-self-serve-creation-countries-and-regions), and [Business verification features](https://ads.tiktok.com/resources/help/article/about-business-registration?lang=en-GB).
- Instagram Shopping product tagging depends on market and account eligibility. Shopify's current guide says tagged products send customers to the seller's website for checkout. Build a robust shareable link and a fast mobile checkout; do not make MODA depend on Instagram-native checkout or product tags. Recheck each boutique's commerce eligibility before promising tags. See [Shopify's Instagram Shopping guide](https://help.shopify.com/en/manual/online-sales-channels/social-commerce/facebook-instagram-by-meta/instagram).
- Türkiye's official 2025 e-commerce report identifies clothing, footwear and accessories as a leading category by annual e-commerce turnover. Its campaign-month table reports trousers and dresses separately. That supports testing apparel; it does not establish Instagram or TikTok demand for those products. The pilot should measure paid orders per available product visit and returns per delivered item, rather than use national category totals as a forecast. See the [Ministry summary](https://etbis.ticaret.gov.tr/tr/Post/postturkiyede-e-ticaretin-gorunumu-2025-raporu-yayimlandi-3) and [campaign-month table, page 57](https://icticaret.ticaret.gov.tr/data/6a02ffdb269de183c0b98c02/T%C3%BCrkiye%27de%20E-Ticaretin%20G%C3%B6r%C3%BCn%C3%BCm%C3%BC%20Raporu%202025.pdf#page=57).

## MODA's first advantage to prove

1. **One clear product page.** Keep one admin-owned product and variant, with each boutique's offer, price, stock and fulfillment details kept separate. Don't merge similar cuts or colors without an explicit match. Show real size measurements and product photos with the seller's permission.
2. **A social post becomes an order.** Give each listing a canonical, mobile-first link and a privacy-preserving campaign code. Preserve the source through browse, cart and order. Avoid requiring a social-platform shop integration to attribute a visit.
3. **Buyer confidence from a small catalog.** Make the boutique identity, stock freshness, measurements, price, per-boutique delivery fee, return request path and tracking state easy to find. The address and delivery total are tracked in [issue #31](https://github.com/Yasin4261/MODA/issues/31); real carrier rates, provider terms and legal return wording remain launch gates.
4. **Low-friction seller onboarding.** Let a boutique manage its own offer and stock on shared variants. When a product is missing, use the Admin-reviewed catalog request flow from [issue #29](https://github.com/Yasin4261/MODA/issues/29). This can shorten setup while keeping product identity and photo rights review under control.
5. **Simple launch economics.** MODA's commission is 0% for the first 12 months from live launch. Keep provider processing costs separate and do not promise a post-year-one rate until actual conversion, return, support and payment costs are known.

## Pilot sequence

Use synthetic data to rehearse the full path first. For a real pilot, recruit three Instagram/TikTok boutiques and 24 permissioned styles across trousers and everyday dresses. Start with share links and one tracked campaign per channel; compare each channel's funnel. Do not begin live orders until issue #18's provider and merchant terms, issue #26's operational rehearsal, issue #31's address/totals, and real product-image permissions are complete.

Report these measures by channel, category and boutique, with the numerator and denominator:

| Stage | Measure |
| --- | --- |
| Reach | Raw valid campaign-link page-load events by channel and source boutique; these are not unique visitors |
| Fit confidence | Size selections and measurement-panel opens per product-page visit |
| Intent | Add-to-cart and quote requests per eligible product visit |
| Purchase | Paid orders per eligible product visit; checkout failures per attempt |
| Fulfillment | In-stock promise accuracy, time to tracking, on-time delivery, and support contacts per order |
| Returns | Return requests per delivered item, reasons, and time to resolution |
| Seller operations | Listing setup time, stock-update age, correction cycles, and seller response time |

Use the results to decide whether MODA should expand the pilot assortment, improve size/stock confidence, or fix checkout and delivery before buying more advertising. See the [pilot decision register](decisions.md) and [roadmap](roadmap.md).
