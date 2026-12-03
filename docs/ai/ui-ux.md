# UI and UX plan

Design a mobile-first storefront with its own MODA identity. The initial assumption is Turkish copy, TRY prices, and responsive desktop layouts for shoppers and seller operations.

| User | Journey | Screens and states |
| --- | --- | --- |
| Customer | Discover and compare | Home, category and search results, product detail with size and color selection, seller offer comparison, empty results and filter reset. |
| Customer | Buy and track | Cart grouped by seller, address and delivery, order review, hosted payment, pending or failed payment recovery, confirmation and seller-level tracking. |
| Customer | Manage an order | Order history, shipment details, return eligibility, item selection and refund status. |
| Seller | Manage a catalog | Seller onboarding, approval status, published product and variant picker, offer list, price and inventory edit. |
| Seller | Fulfill orders | Order queue, shipment and tracking entry, return review and settlement history. |
| Admin | Operate the marketplace | Seller approval queue, product and variant editor, publish controls, order support, and audit history. |

Show the seller, total payable price, shipping cost, estimated delivery and return terms before payment. Make changes to cart price or availability visible before the customer confirms. Preserve form input on recoverable errors and show an actionable status while payment is being confirmed.

Define typography, spacing, color, focus styles and shared components in the first design pass. Produce low-fidelity wireframes for discovery, product detail, cart and checkout first. Test whether shoppers can compare two offers, understand seller-level delivery, and recover from failed payment. Check keyboard navigation, visible focus, labeled controls, and readable contrast on mobile and desktop before merging each affected flow.

See [Admin features](admin.md) for Admin workflows, route proposals, and release priorities.

The first milestone uses an Admin-curated assortment. If a boutique cannot find a matching product or size, its onboarding contact supplies the missing details to an Admin. Evaluate a self-service product request queue after onboarding the first boutiques.
