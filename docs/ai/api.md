# MODA API plan

The React storefront and Seller and Admin interfaces use the same-origin gateway under `/api/v1`. Each endpoint belongs to a hexagonal ASP.NET Core service. Publish OpenAPI contracts as increments are implemented. The starter’s `/api/catalog/products` route stays available during migration.

In the table, **Public** means the route is available before sign-in. Seller access is scoped to the user’s boutique. Customer access is scoped to their own records. Admin permissions are checked for each operation.

| Feature | Proposed routes under `/api/v1` | Owner and access |
| --- | --- | --- |
| Home | `GET /home` for featured categories, campaigns and product sections | Storefront read model, Public. Each section can link to a paginated listing. |
| Categories and products | `GET /categories`, `GET /products/{slug}`, `GET /products/{id}/offers` | Catalog and Offers, Public. Admin owns published product content and variants. Sellers own their offers. |
| Search and pagination | `GET /products?q=&category=&seller=&minPriceMinor=&maxPriceMinor=&sort=&cursor=&limit=` | Catalog read model, Public. Add size, color and stock filters once those fields are indexed. |
| Registration and authentication | `POST /auth/customers/register`, `POST /auth/sellers/register`, `POST /auth/login`, `POST /auth/logout`, `GET /auth/session`, `POST /auth/email/verify`, `POST /auth/password/forgot`, `POST /auth/password/reset` | Identity and Sellers. Customer registration verifies email. Seller registration creates a pending boutique application. Admin accounts are provisioned separately. Logout revokes the active session. |
| Profile and contact data | `GET/PATCH /me`, `POST /me/email-change`, `POST /me/phone-verifications`, `GET/POST /me/addresses`, `PATCH/DELETE /me/addresses/{id}` | Identity and Sellers. Name, surname, verified email, phone and profile photo are private by default. Customer can edit saved delivery addresses. |
| Seller lists and seller data | `GET /sellers`, `GET /sellers/{slug}`, `GET /sellers/{slug}/offers`, `GET/PATCH /seller/profile`, `GET /admin/seller-applications`, `POST /admin/seller-applications/{id}/decisions` | Identity and Sellers. Publish approved boutiques, display name, photo and public location when supplied. Restrict owner contact and business verification data to authorized users. |
| Favorites and saved products | `GET /me/favorites`, `PUT/DELETE /me/favorites/{productId}` | Customer engagement. A favorite is the initial saved-product feature. Add named collections only if customers need them. |
| Cart | `GET /cart`, `PUT/DELETE /cart/items/{offerId}`, `PUT/DELETE /cart/promo-code` | Checkout and Orders, Customer. Cart lines identify a seller offer and quantity. Group by boutique and revalidate prices, discounts and stock before checkout. |
| Checkout and payments | `POST /checkout/quote`, `POST /orders`, `POST /orders/{id}/payment-attempts`, `POST /webhooks/payments/{provider}` | Orders and Payments. The customer approves the quote before placing the order. Require idempotency for order creation and payment attempts. Authenticate provider callbacks separately. |
| Order history and status | `GET /orders?status=&cursor=`, `GET /orders/{id}`, `GET /orders/{id}/timeline`, `GET /seller/orders`, `POST /seller/orders/{id}/shipments`, `POST /orders/{id}/returns` | Orders and Fulfillment. Customer sees their order history and seller-level shipment states. Seller sees only their portion. Status follows explicit payment, shipping, cancellation and return actions. |
| Delivery locations and tracking | `GET /locations/regions`, `GET /locations/regions/{id}/districts`, `GET /orders/{id}/shipments` | Identity owns saved addresses. Fulfillment owns delivery options and tracking. Orders retain the delivery address snapshot used at checkout. Device location is optional and requires consent if added. |
| Comments and ratings | `GET /products/{id}/reviews`, `POST /order-items/{id}/review`, `PATCH/DELETE /me/reviews/{id}`, `POST /admin/reviews/{id}/moderation-decisions` | Customer engagement. Start with a 1–5 rating and comment from a verified purchase. Show aggregate ratings and moderate reported content. |
| Live support chat | `POST /support/conversations`, `GET /support/conversations`, `GET/POST /support/conversations/{id}/messages`, `POST /admin/support/conversations/{id}/assignments` | Support. Persist history in PostgreSQL and deliver live updates through an authenticated SignalR connection. Customer, Seller, and assigned Admin access depends on conversation membership. |
| Photos and media | `POST /media/uploads`, `POST /media/uploads/{id}/complete`, `PUT /me/photo`, `PUT /admin/products/{id}/photos` | Media adapter and owning service. Store files in object storage and save metadata in PostgreSQL. Authorize by purpose, validate file content and keep private attachments private. |
| Admin product data and seller stock | `POST /admin/products`, `PATCH /admin/products/{id}`, `POST /admin/products/{id}/variants`, `POST /admin/products/{id}/publication`, `GET/POST /seller/offers`, `PATCH /seller/offers/{id}`, `POST /seller/offers/{id}/stock-adjustments` | Catalog and Offers and Inventory. Admin owns product pages. A seller links their offer to a published variant and manages their own price and stock. Inventory records adjustments and reservations. |
| Discounts and campaigns | `GET /campaigns`, `GET /campaigns/{slug}`, `POST /admin/campaigns`, `PATCH /admin/campaigns/{id}`, `POST /seller/campaigns/{id}/enrollments` | Promotions. Validate date, eligibility, usage limits, funding, and stacking on the server. Freeze applied discounts in order snapshots. |
| Gamification | `GET /me/rewards/balance`, `GET /me/rewards/history`, `GET /rewards/challenges` | Customer engagement. Start with a points ledger and explicit award and reversal rules. Award only after a qualifying order event. Deduplicate events and reverse awards when eligibility changes. |

## Contract and data rules

- Use opaque cursors, deterministic sort order with an ID tie-breaker, and a bounded page size such as 24 by default and 100 maximum. Return `items` and `nextCursor`. Bind the cursor to the applied filters and sort.
- Use structured problem responses and consistent status codes. Return generic password recovery responses and apply throttling. Verify email and phone changes before replacing the account’s verified contact details.
- Use integer minor units with currency code `TRY` for prices, discounts, and totals. Keep raw contact details and precise addresses out of public responses. Give sellers the shipping information needed for their own orders.
- Apply field-level authorization and audit privileged access to sensitive customer or seller data. Authorize chat history and connection membership independently. Record retention decisions before enabling live support.
- Document every route’s schema, role, ownership check, pagination, and failure cases. Attach contract and test changes to the corresponding GitHub issue and pull request.

## First milestone contract

The initial working subset supports public search with `GET /api/v1/products?q=`, immediate publication of a product and its sizes with `POST /api/v1/admin/products`, and offer creation and versioned updates with `POST /api/v1/seller/offers` and `PUT /api/v1/seller/offers/{id}`. Products, variants and offers expose stable IDs. Staff sign in through the development session fixture. The planned browse and identity phase below extends this subset with pagination, registration, and managed accounts.

## Catalog product detail contract

The public `GET /api/catalog/products/{slug}?lang=tr|en` response includes localized `color`, `material`, `description` and `measurementMethod` fields when supplied. Each variant can include `measurements`, an array of `{ key, labelTr, labelEn, value, unit }`; values are positive centimeters, keyed within their variant. These are shared Catalog attributes. Boutique price, stock and shipping data stay on seller offers. Existing products and draft JSON that omit the optional fields remain valid and render without empty detail sections.

Admin draft create/save accepts the same four optional localized text fields and optional `variants[].measurements`. Catalog validates bounded text, unique stable measurement keys, both Turkish and English labels, and centimeter values with at most two decimals. Draft preview and publication return/persist the same product detail contract. Include these response and request fields in any future generated OpenAPI schema.

## Delivery sequence

1. **Browse and identity** — Home, categories, product detail, seller lists, search, pagination, customer and seller registration, recovery, and profiles. Verify admin publishing and seller isolation.
2. **Purchase** — Favorites, stock reservations, cart, checkout, payment, order history, location selection and tracking. Verify replay, stock contention, seller-level shipment status, and private address access.
3. **Marketplace operations** — Product and profile photo workflows, reviews, campaign and discount management, seller operations, and live support. Basic catalog photos can ship with browse. Verify media permissions, campaign limits, review eligibility, and chat isolation.
4. **Rewards** — Define points economics and return behavior, then implement and test the rewards ledger, reversals and duplicate events.

Open product decisions include whether guests can keep a cart, whether liked and saved products should be separate, which locations and carriers to support, chat staffing hours, and who funds promotions and rewards.

See [Admin features](admin.md) for Admin workflows, route proposals, and release priorities.
