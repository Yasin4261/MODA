# UI and UX plan

Design a mobile-first storefront with its own MODA identity. The initial assumption is Turkish copy, TRY prices, and responsive desktop layouts for shoppers and seller operations.

The header uses the editorial wordmark from [the brand source](../../marketing/brand/README.md). Import the maintained SVG during the storefront build and reuse it across interfaces that need the logo.

Catalog searches can be submitted to a shareable URL alongside size, availability and price filters. Browser back and forward restore the submitted search and filters. Typing updates results after a short delay.

| User | Journey | Screens and states |
| --- | --- | --- |
| Customer | Discover products | Home, category and search results, boutique product detail with size and color selection, empty results and filter reset. |
| Customer | Buy and track | Cart grouped by seller, address and delivery, order review, hosted payment, pending or failed payment recovery, confirmation and seller-level tracking. |
| Customer | Manage an order | Order history, shipment details, return eligibility, item selection and refund status. |
| Seller | Manage a catalog | Seller onboarding, approval status, published product and variant picker, offer list, price and inventory edit. |
| Seller | Fulfill orders | Order queue, shipment and tracking entry, return review and settlement history. |
| Admin | Operate the marketplace | Seller approval queue, product and variant editor, publish controls, order support, and audit history. |

Show the seller, total payable price, shipping cost, estimated delivery and return terms before payment. Make changes to cart price or availability visible before the customer confirms. Preserve form input on recoverable errors and show an actionable status while payment is being confirmed.

Define typography, spacing, color, focus styles and shared components in the first design pass. Produce low-fidelity wireframes for discovery, product detail, cart and checkout first. Check whether shoppers can find products, identify the selling boutique, understand delivery and recover from failed payment. Check keyboard navigation, visible focus, labeled controls, and readable contrast on mobile and desktop before merging each affected flow.

See [Admin features](admin.md) for Admin workflows, route proposals, and release priorities.

The first milestone uses an Admin-curated assortment. If a boutique cannot find a matching product or size, its onboarding contact supplies the missing details to an Admin. During the social boutique pilot record time to publish, missing sizes and mistaken matches. Use this evidence to prioritize the [seller product request and admin review queue](https://github.com/Yasin4261/MODA/issues/29).

## Competitive review and purchase decisions

Trendyol groups help around order, delivery and return questions. For MODA, put parcel tracking and the next return action against each boutique in the customer's order. Test whether a shopper can identify which parcel contains a returned item. [Trendyol order help](https://www.trendyol.com/yardim/siparisler)

Zalando uses measurements and detailed imagery to help shoppers choose a fit. MODA's current product model supplies size labels and ordered images. Start with a front view, back view and fabric detail from the boutique assortment. Pilot a category-specific measurement guide with the catalog owner before adding fit recommendations. [Zalando size and fit](https://blog.zalando.com/en/technology/how-zalando-uses-technology-help-customers-find-right-size)

Keep the existing monochrome identity. On the product page, give photography the largest area, then show the selected size, price and selling boutique alongside the purchase action. Keep unavailable sizes discoverable and explain the state in text. On phones, stack the gallery, sizes and buying controls in reading order. On large screens, place the gallery alongside the buying controls. Show delivery cost and estimated dates once the fulfillment service can supply them.

For design review, capture the same product at 320, 768 and 1440 CSS pixels in both languages. Include a long boutique name, a missing photo, a sold-out size and two differently priced offers. Check focus after switching images and sizes. During the pilot, ask shoppers to find a size within budget, identify the selling boutique, explain their total and locate a return. Record completion, wrong selections and where assistance was needed, then revise the screen with the most repeated failure.

The current catalog journey explicitly checks grayscale on product photos. That hides color information even when a boutique supplies a color image. Preserve monochrome typography and controls, then verify a colored fabric sample against its supplied photograph. Track the catalog fields, admin workflow and updated visual check in [product color, materials and measurements](https://github.com/Yasin4261/MODA/issues/27).

### First implementation check

The product detail now shows the ordered photo gallery and a keyboard-operable size selector. Each boutique has a separate catalog listing. The product detail shows the selected boutique and its price and stock for the chosen size. Shipping is shown in the delivery quote. Local Chrome verified the seeded Canvas Tote through Nginx at 320, 768 and 1440 pixels. Browser fixtures separately exercised multiple and broken photos, keyboard navigation, Turkish and English, a sold-out size and a customer cart action. Pilot shoppers still need to validate whether these controls answer their purchase questions.
