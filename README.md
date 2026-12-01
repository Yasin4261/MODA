# MODA

MODA is a multi-seller marketplace starter with ASP.NET Core 10 catalog and inventory services, separate PostgreSQL stores, and a React storefront. Customers search published products and compare offers in TRY by size.

## Run with Docker

Start Docker and run from the repository root.

```sh
docker compose up --build -d
docker compose ps
```

- Storefront at http://localhost:5173
- Catalog API at http://localhost:5080/api/catalog/products
- API health at http://localhost:5080/health

Nginx forwards same-origin API requests to Catalog. Catalog reads matching published products and fetches offers for their variant IDs from Inventory in one internal request. Inventory owns offer prices, stock, versions and seller ownership checks. If Inventory is unavailable, browsing returns HTTP 503 and the storefront offers a retry.

### Try the boutique workflow

Browse as a visitor or select **Staff sign in**. Compose enables development-only staff accounts. Use `admin` with `admin-local` to publish a product with comma-separated sizes. Use `deniz` with `deniz-local` and `kiyi` with `kiyi-local` to list the same size from separate boutiques. Sign out and search by product name to compare both offers. Sellers can update their own prices and stock. A stale version or mismatched owner returns a conflict and preserves the stored offer.

Each service applies numbered SQL migrations at startup with Npgsql. The initial migrations preserve the three starter products. The Catalog and Inventory data volumes persist across `docker compose down`. Configure database passwords and the internal service key in the Compose environment. The sample staff accounts are pre-approved local fixtures. Production identity, account approval and MFA are separate increments.

### Browser verification

Run against an isolated Compose project with fresh volumes. These checks create a product and offers.

```sh
export COMPOSE_PROJECT_NAME=moda-verify STOREFRONT_PORT=15173 CATALOG_PORT=15080
export MODA_TEST_SLUG="catalog-check-$(date +%s)"
docker compose up --build -d --wait
docker compose build catalog-test
docker compose run --rm catalog-test
docker compose restart inventory api
docker compose run --rm catalog-test verify-restart
docker compose down
```

The Chromium test uses the UI to publish two sizes, add and update boutique offers, and compare them through customer search. It also verifies anonymous, cross-boutique and stale writes, then checks persisted results after restart. See the [end-to-end plan](docs/ai/README.md) for subsequent releases.

## PostgreSQL database plan

Give each service its own PostgreSQL database and version its schema with service-owned migrations. The first services use numbered SQL migrations through Npgsql. See the [hexagonal microservice architecture](docs/ai/architecture.md) for ownership. Assume a Turkey-first launch with TRY and one stock pool per seller offer. A size or color belongs to a product variant, and each seller sets its own price and stock by listing an offer for that variant.

| Area | Proposed tables and relationships |
| --- | --- |
| Accounts | ASP.NET Core Identity users and roles. `customer_addresses` belong to users. `sellers` own offers, and `seller_members` link staff accounts to sellers with a role. |
| Catalog | `brands` and hierarchical `categories` organize `products`. Each product has `product_variants` and `product_images`, with optional variant-specific images. Define category attributes and allowed values for searchable filters. |
| Offers and inventory | `seller_offers` link sellers to variants and hold seller SKU, price, currency, and listing status. `inventory` stores on-hand and reserved quantities per offer. `inventory_reservations` record quantity, order line, expiry, and status. |
| Shopping cart | `carts` belong to customers. `cart_items` reference offers and store quantities. Revalidate prices and stock at checkout. |
| Orders | `orders` represent customer checkouts and hold delivery and billing snapshots. `seller_orders` split each checkout by seller. `order_items` belong to seller orders and retain purchased SKU, product name, variant, unit price, taxes, discounts, and commission snapshots. |
| Payments | `payment_attempts` reference customer orders. `payment_events` deduplicate provider webhooks. `refunds` and `refund_items` record funds returned against payment attempts and order lines. |
| Fulfillment and returns | `shipments` belong to seller orders. `shipment_items` allocate quantities to parcels. `returns` and `return_items` record requests and quantities for each seller order. |
| Seller settlements | `seller_ledger_entries` record sales, commission, refunds and adjustments. `seller_payouts` batch eligible entries for payment to a seller. |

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
