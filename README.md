# MODA

MODA is a multi-seller marketplace starter with ASP.NET Core 10 Catalog, Inventory, Identity, Checkout, Payments, and Fulfillment services, separate PostgreSQL stores, and a React storefront. Customers search published products and compare offers in TRY by size.

## Run with Docker

Start Docker and run from the repository root.

```sh
MODA_PAYMENT_SIMULATOR_ENABLED=true MODA_SYNTHETIC_SHIPPING_ENABLED=true MODA_SYNTHETIC_SHIPPING_FEE_MINOR=6000 docker compose up --build -d
docker compose ps
```

- Storefront at http://localhost:5173
- Catalog API at http://localhost:5080/api/catalog/products
- API health at http://localhost:5080/health
- Local verification and recovery inbox at http://localhost:8025

Nginx forwards same-origin API requests to Catalog. Catalog reads matching published products, fetches offers for their variant IDs from Inventory, and checks which boutiques are active with Identity. Inventory owns offer prices, stock, versions and seller ownership checks. If a dependency needed for browsing is unavailable, the storefront receives HTTP 503 and offers a retry.

### Try the boutique workflow

Browse as a visitor or select **Sign in**. Compose enables development-only staff accounts. Use `admin` with `admin-local` to publish a product with comma-separated sizes. Use `deniz` with `deniz-local` and `kiyi` with `kiyi-local` to list the same size from separate boutiques. Sign out and search by product name to compare both offers. Sellers can update their own prices and stock. A stale version or mismatched owner returns a conflict and preserves the stored offer.

In Development, each service applies its numbered SQL migrations at startup. In Staging and Production, run each service with `--migrate` as a release step before starting the application; normal startup checks that every migration shipped with that service is recorded and fails without applying DDL if history is incomplete. The migration command performs no web-host startup, worker startup, or Identity account seeding. The initial migrations preserve the three starter products. The service databases persist across `docker compose down`. The payment simulator and synthetic shipping are opt-in local test fixtures, disabled by default and blocked outside Development. The TRY 60 per-boutique amount is a synthetic test fee, not a carrier quote or production rate. Delivery amounts are shown separately and remain unallocated in seller settlement until the fee bearer is decided. Neither fixture accepts live money or enables a real pilot.

### Managed accounts

Choose **Create a customer account** or **Apply as a boutique** on the sign-in page. Open the verification email in the local Mailpit inbox, follow the link, and sign in with the registered email address. Boutique applicants can sign in to check their status. An admin approves the boutique from **Boutique applications** before it can manage offers.

Suspending a boutique hides its offers from browsing, revokes its current sessions, and prevents sign-in and offer writes while suspended. Reactivation restores access through a new sign-in. Password reset revokes existing account sessions. Follow the recovery email link to choose a new password.

Seller and Admin accounts must enroll an authenticator before receiving a privileged session. The first password login starts enrollment; later logins require a time-based code or one of the single-use recovery codes. Keep the Identity data-protection key volume persistent so stored authenticator secrets remain readable after redeploys. Use the Staging Compose overlay below for staging; it sets Staging on every ASP.NET service and uses SMTP. Mailpit is for local development.

Set distinct `FULFILLMENT_KEY` and `FULFILLMENT_ADMIN_KEY` deployment secrets. `FULFILLMENT_ADMIN_KEY` must contain at least 32 UTF-8 bytes and is required outside Development.

Set distinct `CHECKOUT_KEY` and `CHECKOUT_ADMIN_KEY` deployment secrets. `CHECKOUT_ADMIN_KEY` must contain at least 32 UTF-8 bytes and is required outside Development. It is provided only to the API gateway and Checkout service.

Promotions uses its own `PROMOTIONS_PASSWORD` database secret and `PROMOTIONS_KEY` service credential. Outside Development, `PROMOTIONS_KEY` and the separate `CHECKOUT_PROMOTIONS_KEY` (for the narrow paid-order aggregate read) must each be at least 32 bytes and must not use local defaults. Keep all three distinct from other service credentials.

Support-assisted MFA recovery defaults to enabled in Development and disabled in Staging/Production. In Compose, set `MODA_SUPPORT_MFA_RECOVERY_ENABLED=true` only after the marketplace owner approves the independent identity-check methods and evidence-retention policy in [the security decisions](docs/ai/decisions.md).

Provision the first staging admin with `MODA_BOOTSTRAP_ADMIN_EMAIL` and `MODA_BOOTSTRAP_ADMIN_PASSWORD`. Identity creates the admin on startup if that email is unused. Remove the bootstrap password from the deployment environment after confirming access; later restarts do not need it. Existing administrator passwords are managed through account recovery.

### Staging Compose

The staging overlay requires deployment-provided values and rejects missing or weak database and service credentials. Generate each database password, service key, admin key, and webhook secret independently. The example uses the Git-ignored `.env.staging.local`; use a secret manager for deployed environments.

```sh
umask 077
for name in \
  POSTGRES_PASSWORD INVENTORY_PASSWORD IDENTITY_PASSWORD CHECKOUT_PASSWORD \
  PAYMENTS_PASSWORD FULFILLMENT_PASSWORD PROMOTIONS_PASSWORD \
  INVENTORY_KEY IDENTITY_KEY CHECKOUT_KEY PROMOTIONS_KEY FULFILLMENT_KEY PAYMENTS_KEY \
  CHECKOUT_ADMIN_KEY FULFILLMENT_ADMIN_KEY PAYMENTS_ADMIN_KEY \
  CHECKOUT_PROMOTIONS_KEY PAYMENT_WEBHOOK_SECRET; do
  printf '%s=%s\n' "$name" "$(openssl rand -hex 32)"
done > .env.staging.local
cat >> .env.staging.local <<'EOF'
MODA_PUBLIC_BASE_URL=https://shop.example.com
MODA_EMAIL_FROM_ADDRESS=accounts@example.com
MODA_SMTP_HOST=smtp.example.com
MODA_SMTP_PORT=587
MODA_BOOTSTRAP_ADMIN_EMAIL=admin@example.com
MODA_BOOTSTRAP_ADMIN_NAME=MODA Administrator
EOF
printf 'MODA_BOOTSTRAP_ADMIN_PASSWORD=!%s\n' "$(openssl rand -base64 48)" >> .env.staging.local
docker compose --env-file .env.staging.local -p moda-staging -f compose.yaml -f compose.staging.yaml config --quiet
docker compose --env-file .env.staging.local -p moda-staging -f compose.yaml -f compose.staging.yaml up -d --wait db inventory-db identity-db checkout-db payments-db fulfillment-db promotions-db
docker compose --env-file .env.staging.local -p moda-staging -f compose.yaml -f compose.staging.yaml build api inventory identity checkout payments fulfillment promotions
docker compose --env-file .env.staging.local -p moda-staging -f compose.yaml -f compose.staging.yaml run --rm --no-deps api --migrate
docker compose --env-file .env.staging.local -p moda-staging -f compose.yaml -f compose.staging.yaml run --rm --no-deps inventory --migrate
docker compose --env-file .env.staging.local -p moda-staging -f compose.yaml -f compose.staging.yaml run --rm --no-deps identity --migrate
docker compose --env-file .env.staging.local -p moda-staging -f compose.yaml -f compose.staging.yaml run --rm --no-deps checkout --migrate
docker compose --env-file .env.staging.local -p moda-staging -f compose.yaml -f compose.staging.yaml run --rm --no-deps payments --migrate
docker compose --env-file .env.staging.local -p moda-staging -f compose.yaml -f compose.staging.yaml run --rm --no-deps fulfillment --migrate
docker compose --env-file .env.staging.local -p moda-staging -f compose.yaml -f compose.staging.yaml run --rm --no-deps promotions --migrate
docker compose --env-file .env.staging.local -p moda-staging -f compose.yaml -f compose.staging.yaml up --build -d --wait
```

The required secret names are the seven database passwords and eleven service/admin/webhook keys shown in the generation loop. `MODA_PUBLIC_BASE_URL`, `MODA_EMAIL_FROM_ADDRESS`, `MODA_SMTP_HOST`, `MODA_SMTP_PORT`, and `MODA_BOOTSTRAP_ADMIN_EMAIL` are also required. Set `MODA_BOOTSTRAP_ADMIN_PASSWORD` for the initial Admin creation, then remove it after confirming access; Staging Compose allows later restarts without it. Configure SMTP credentials when the relay requires them. Put a TLS reverse proxy in front of the loopback-bound storefront and use its HTTPS origin for `MODA_PUBLIC_BASE_URL`. Staging disables payment and shipping simulators, does not start Mailpit or the catalog test fixture, removes development demo passwords and the MFA fixture secret, and requires secure session cookies. Persist the Identity data-protection volume and keep the same Compose project name across deploys.

### Bilingual catalog

Admins enter Turkish and English product names and categories when publishing. The Admin product list can update either locale, variants, and photo metadata later. Saving a draft keeps the current public product unchanged; preview shows the draft, and publish replaces the public content. Archiving hides the product from customer and seller browse while retaining its variant IDs and offers. Catalog reads accept `lang=tr` or `lang=en` and return the selected text in the existing `name` and `category` fields; omitting `lang` keeps the Turkish default. Search matches either language. A missing translation falls back to Turkish, then to existing `products.name` and `products.category` values, so earlier products stay visible.

Catalog stores product image metadata. Admins can save same-origin `/catalog/...` paths or HTTPS image URLs with alternative text. Catalog cards use the first ordered photo. The product page lets shoppers browse all photos with thumbnails, arrow controls or the keyboard, and shows a placeholder for missing images. Selecting a size displays its boutique offers with available stock first, then by price.

For API clients, `GET /api/v1/products?q=keten&lang=en` searches all catalog text and returns English display fields where present. Admin clients can `POST /api/v1/admin/products` with `translations: { tr: { name, category }, en: { name, category } }` and update entries with `PUT /api/v1/admin/products/{id}` using the same `translations` object. The previous `name` and `category` fields remain accepted by the publish endpoint as a legacy fallback.

Admin catalog writes require a `reason` of up to 500 characters. The Catalog audit store records it with the actor, permission, action, target, outcome, and trusted correlation ID. The staged Admin API accepts `POST /api/v1/admin/products/drafts`, `PUT /api/v1/admin/products/{id}/draft`, and `GET /api/v1/admin/products/{id}/preview?lang=en`. Publish and archive with `POST /api/v1/admin/products/{id}/publish` and `/archive`, passing `{ "reason": "..." }` to each write endpoint. Draft variants carry IDs from published variants; deactivating a variant keeps its ID attached to existing boutique offers.

Sellers can search the shared catalog from **Request catalog products** on `/seller`. If the exact model is missing, they submit brand, model, color, category, suggested copy, sizes and measurements, plus HTTPS image links with a usage-right basis and explicit attestation. Repeated submissions are idempotent per boutique and similar model/color combinations remain separate. Admins review requests at `/admin`: attach an exact match to an existing published product, create an unpublished bilingual draft, or ask the seller for corrections. The seller can revise a request only after corrections are requested. When an Admin draft includes request images, the Admin must confirm usage-right review; Catalog records the attestation and the decision history. This confirmation does not replace keeping licence evidence required for a live pilot.

### Cart and reservations

Sign in as a customer, open a product, and add an available boutique offer to the cart. The cart groups offers by boutique. **Review quote** rechecks current prices and available stock. **Reserve stock** opens an order with one seller order per boutique and the hold deadline once Inventory accepts it. Expiry releases stock for another customer. After the reservation, the local sandbox can simulate payment success or decline. Confirmed orders appear in each boutique's **Orders and shipping** panel; customers can see boutique-entered tracking and request a return for delivered items. Return requests await review and do not trigger a refund. Weekly seller settlement runs are report-only simulations: no funds are transferred. The local quote lasts five minutes and the stock hold defaults to fifteen minutes. See the [checkout contract](docs/ai/checkout-milestone.md) for state transitions and configuration.

### Instagram and TikTok share links

An approved boutique can open **Social links** on `/seller`, select one of its active offers, and create an Instagram or TikTok link. The link opens the shared product with its selected variant; shoppers can compare every active boutique offer. The random campaign code is shown once. Copy it before leaving the screen, because later reports cannot recover it. A customer can register or sign in and return to that product link safely.

Seller reports count raw valid product-page load events, not unique people. A conversion appears only after local payment capture and order confirmation, with aggregate counts split between the source boutique and purchased boutiques. The purchased-boutique breakdown counts seller-order rows in Checkout; it does not indicate shipment or delivery. Reports contain no buyer/order details. This is synthetic-only measurement: callers can replay a raw view, so the count is not billable reach. Keep real social campaigns and live orders gated until payment/provider, support, shipping/return, and image-rights decisions are complete. See [social campaign scope and pilot gates](docs/ai/social-campaigns.md).

### Browser verification

Run against an isolated Compose project with fresh volumes. These checks create a product and offers.

```sh
export COMPOSE_PROJECT_NAME=moda-verify STOREFRONT_PORT=15173 CATALOG_PORT=15080 MODA_MAIL_PORT=18025
export MODA_RESERVATION_TTL_SECONDS=8 MODA_AUTH_RATE_LIMIT=100
export MODA_TEST_SLUG="catalog-check-$(date +%s)"
export MODA_DEVELOPMENT_MFA_SECRET=JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP
export MODA_TEST_MFA_SECRET="$MODA_DEVELOPMENT_MFA_SECRET"
docker compose up --build -d --wait
docker compose build catalog-test
docker compose run --rm catalog-test
docker compose restart inventory api
docker compose run --rm catalog-test verify-restart
docker compose run --rm --entrypoint node catalog-test identity.mjs
docker compose run --rm --entrypoint node catalog-test admin-audit-failures.mjs
docker compose run --rm --entrypoint node catalog-test management.mjs
docker compose run --rm --entrypoint node catalog-test catalog-admin.mjs
docker compose run --rm --entrypoint node catalog-test catalog-requests.mjs
docker compose run --rm --entrypoint node catalog-test inventory.mjs
docker compose run --rm --entrypoint node catalog-test checkout.mjs
docker compose down --volumes
```

The checks cover bilingual publishing, Admin drafts and photo previews, seller product requests, idempotency, seller isolation, image-rights attestations, responsive request flows, scoped access, durable audits for authorized conflicts and invalid references, responsive browse and detail, offer updates, account recovery, boutique approval, and customer checkout. They verify restart persistence, checkout idempotency, stock contention, and expiry. See the [end-to-end plan](docs/ai/README.md) for subsequent releases.

## PostgreSQL database plan

Give each service its own PostgreSQL database and version its schema with service-owned migrations. The first services use numbered SQL migrations through Npgsql. See the [hexagonal microservice architecture](docs/ai/architecture.md) for ownership. Assume a Turkey-first launch with TRY and one stock pool per seller offer. A size or color belongs to a product variant, and each seller sets its own price and stock by listing an offer for that variant.

| Area | Proposed tables and relationships |
| --- | --- |
| Accounts | ASP.NET Core Identity users and roles. `customer_addresses` belong to users. `sellers` own offers, and `seller_members` link staff accounts to sellers with a role. |
| Catalog | `brands` and hierarchical `categories` organize `products`. `product_translations` stores Turkish and English names and categories; legacy `products.name` and `products.category` remain the fallback. The starter uses `variants`, `product_images`, and persisted `product_drafts` for unpublished content; variant IDs stay stable as labels change or a variant is deactivated. `seller_catalog_requests` stores seller-scoped product requests and `seller_catalog_request_events` stores submission, revision, image-rights and Admin decision history. Define category attributes and allowed values for searchable filters. |
| Offers and inventory | `seller_offers` link sellers to variants and hold seller SKU, price, currency, and listing status. `inventory` stores on-hand and reserved quantities per offer. `inventory_reservations` record quantity, order line, expiry, and status. |
| Shopping cart | `carts` belong to customers and may retain an opaque first-add `campaign_id` plus a capture-lock flag. `cart_items` reference offers and store quantities. Revalidate prices and stock at checkout. |
| Orders | `orders` represent customer checkouts and hold delivery and billing snapshots plus an optional opaque campaign ID. `seller_orders` split each checkout by seller. `order_items` belong to seller orders and retain purchased SKU, product name, variant, unit price, taxes, discounts, and commission snapshots. |
| Payments | `payment_attempts` reference customer orders. `payment_events` deduplicate provider webhooks. `refunds` and `refund_items` record funds returned against payment attempts and order lines. |
| Fulfillment and returns | `shipments` belong to seller orders. `shipment_items` allocate quantities to parcels. `returns` and `return_items` record requests and quantities for each seller order. |
| Seller settlements | `seller_ledger_entries` record sales, commission, refunds and adjustments. `seller_payouts` batch eligible entries for payment to a seller. |
| Promotions | `share_links` store seller-owned social channel, offer/product target, one-way SHA-256 code digest, revocation time and raw page-load aggregate. Checkout owns the opaque attribution IDs and paid/confirmed seller aggregates; no visitor or visit-level table is created. |

### Data rules and checkout

- Use UUID primary keys and explicit foreign keys within each service database. Store cross-service references as IDs. Scope seller writes to the authenticated seller membership. Use composite foreign keys where necessary to prevent an order line or fulfillment entry from referencing another seller's rows.
- Use `bigint` minor units and a three-letter currency code for money. Store timestamps as `timestamptz`. Keep order snapshots and financial records after catalog or customer address edits.
- Enforce uniqueness for product slugs, `(seller_id, variant_id)`, `(seller_id, seller_sku)`, `(cart_id, offer_id)`, and `(order_id, seller_id)` on seller orders. Add indexes for catalog filters, offer lookup by variant, customer and seller order history, and reservation expiry. Index foreign keys used for joins and deletes.
- Create the order and seller order lines in the Orders database, then coordinate reservations with Offers and Inventory. Guard stock updates in the inventory transaction so `0 <= reserved <= on_hand` holds through concurrent checkouts. Use a customer-scoped checkout idempotency key.
- Start payment after committing the reservation. Deduplicate provider events by provider and event ID. Apply each service’s state transitions in its local transaction and synchronize outcomes through durable messages. Confirmations consume active reservations, while failure or expiry releases them. Reconcile late successful payments against expired reservations before fulfillment.
- Apply quantity limits to partial shipments, returns and refunds. Record seller ledger adjustments as new entries so settlements remain auditable.

### Migration sequence

1. **Catalog** — Add Catalog and Offers and Inventory databases and seed their data. Add Identity and Sellers when account and seller management begins. Seed demo data in development and switch the catalog endpoints to PostgreSQL.
2. **Checkout** — Add carts, customer addresses, orders, seller orders, order lines and reservations. Verify concurrent checkout and reservation expiry against PostgreSQL.
3. **Operations** — Add payment attempts and webhook handling, shipments, returns, refunds and seller settlements.
