# Hexagonal microservice architecture

MODA will use independently deployable ASP.NET Core services. Each service applies hexagonal architecture. React provides customer, boutique seller, and admin interfaces. Nginx serves the frontend and routes same-origin API requests through an API gateway. Only the edge is public in production.

| Service | Owns |
| --- | --- |
| Identity and Sellers | Accounts, seller approval, memberships and permissions |
| Catalog | Admin-managed products, categories, variants and media |
| Offers and Inventory | Seller offers, prices in TRY, stock and reservations |
| Checkout and Orders | Carts, customer orders, seller orders, purchase snapshots, campaign attribution IDs, checkout funnel aggregates and checkout coordination |
| Payments and Settlements | Payment attempts, provider callbacks, refunds and seller ledger |
| Fulfillment | Shipments, tracking and returns |
| Customer Engagement | Favorites, verified reviews and rewards ledger |
| Promotions | Campaigns, eligibility and discount rules; opaque social share links, raw page-load aggregates, and fit counters by Catalog variant |
| Support | Conversation membership, chat history and support assignment |

Admin screens call the service that owns the relevant action. For example, Catalog authorizes product publishing and Offers and Inventory authorizes boutique staff to update their own offers. A catalog read model can combine published variants and available offers for browse pages. Checkout revalidates offer terms and availability with Offers and Inventory.

## Ports and adapters

Each service has a domain for business rules and an application layer for use cases and their ports. Inbound adapters include ASP.NET Core endpoints and message consumers. Outbound adapters implement persistence, messaging and provider ports using EF Core, the message transport, or provider clients. The host wires dependencies. Domain and application code depend inward. HTTP, EF Core and broker details stay in adapters.

Each service owns its PostgreSQL database, migrations and credentials. Local Docker Compose can host several logical databases on one PostgreSQL instance. Services exchange IDs, API responses and versioned messages. Keep foreign keys, transactions and query joins within each service database. Build read projections where screens need cross-service data.

## First catalog release

Catalog serves the browser edge in Compose and requests current offers for matching variants in one synchronous Inventory call. Inventory is internal and accepts requests with a service credential. Catalog derives seller identity from a signed session. Inventory enforces ownership and optimistic concurrency in the write statement. An unavailable Inventory response fails the combined read. The database adapter and inventory HTTP adapter implement service ports. The original milestone used local identity fixtures. The current Identity service supports verified accounts, boutique approval and revocable sessions as described below.

## Verified product reviews

Checkout owns paid-order eligibility and returns the purchased variant only for the authenticated customer. Catalog resolves the variant to a published product. Customer Engagement owns review content, versioned moderation state and append-only moderation events. The gateway enforces the separate global Admin moderation grant. Public review projections exclude customer and order identifiers.

## Customer favorites

Customer Engagement stores unique Identity subject and Catalog product ID pairs in its own database. The gateway validates the Customer session and checks Catalog publication before saving. Catalog supplies localized names for published favorites. The service exposes a persistence port through its application layer and has no cross-service foreign keys. See the [service contract](../../backend/Moda.Engagement/README.md).

## Managed accounts and checkout

Identity owns account credentials, verification, boutique applications, memberships, and revocable sessions in its own PostgreSQL store. Catalog relays public account requests and validates the session with Identity before evaluating a protected Catalog or Checkout route. Public catalog reads include offers only from approved active boutiques.

Catalog serves localized published products and active variants. Admins stage edits, photos, and variant changes in a persisted draft before publishing them. Variant IDs survive label changes and archiving so Inventory can retain its offer references.

Checkout and Orders owns carts, quotes, order snapshots and the reservation command worker in a separate PostgreSQL store. The gateway passes the verified Customer ID with an internal service credential. Checkout reads offer terms from Inventory, labels from Catalog, and active boutique status from Identity. Inventory owns held quantities, contention and expiry. Checkout reconciles order status from Inventory's reservation result. [Checkout contract](checkout-milestone.md)

Issues [#39](https://github.com/Yasin4261/MODA/issues/39) and [#46](https://github.com/Yasin4261/MODA/issues/46) implement a synthetic Instagram/TikTok funnel. Promotions creates seller-owned links after Inventory confirms an active offer and Catalog confirms a published product target. It stores only a SHA-256 digest of each 256-bit random code, a stable Catalog category ID and the category label snapshot captured at link creation. Raw page-load and fit interactions increment aggregate counters; fit counts are grouped by campaign and selected Catalog variant. No visitor identity, cookie, IP-derived profile or per-interaction fit row is created. These request counts are replayable and non-unique.

Checkout validates campaign attribution on a customer's first successful cart add and carries the campaign ID through cart, quote and order records. It owns aggregate counts for successful first-touch cart additions, idempotently created quotes and payment attempts/outcomes. Conversion counts increment only for confirmed orders with captured payment. Promotions reads those Checkout aggregates and adds its own page-load and fit aggregates to the seller report. Seller links use 100-row keyset pages; nested fit-variant and purchased-boutique results are capped at 50 and 100 rows respectively with omitted-row counts. Reports are scoped to the campaign owner, distinguish the source boutique from purchased boutiques, and use Checkout seller-order rows; they never include buyer or order identifiers and do not represent shipment or delivery status. Reports do not calculate conversion rates from raw page-load counts. This slice uses synthetic fixtures only and does not create discounts, commission, paid ad buying or social-platform API integrations.

## Checkout coordination

1. Checkout and Orders records a pending order, seller orders and purchase snapshots under a customer-scoped idempotency key. It requests stock reservation with a durable order identifier.
2. Offers and Inventory revalidates the proposed offers and reserves stock in a local transaction. It returns the verified offer terms and reservation expiry. Checkout continues only when those terms match the customer-approved totals.
3. Payments and Settlements starts the provider flow after reservation, applies verified provider events idempotently, and reports the outcome to Checkout and Orders.
4. On successful payment, Checkout and Orders requests reservation consumption and confirms the order after Inventory acknowledges it. Failed or expired attempts release held stock. A late successful payment after reservation expiry enters reconciliation and blocks fulfillment until stock is secured or the payment is reversed.
5. Fulfillment starts from the confirmed order and publishes shipment and return updates. Orders updates customer-facing status from those messages.

Use a transactional outbox for durable cross-service messages and an inbox or equivalent consumer deduplication. Persist coordination state and retry safely after interruption. Correlate messages with the order ID, expectation or attempt ID, and trace ID. Choose the message transport before implementing the first asynchronous workflow.

## Delivery boundaries

Publish OpenAPI contracts for synchronous calls and document event schemas and compatibility expectations. Test ports and domain rules in isolation, adapters against their dependencies, and cross-service workflows in Docker Compose. Each service builds and deploys independently. Record a separate release decision for gateway and message transport selection.

See the [API plan](api.md) for gateway routes, ownership, and feature sequencing. Home and search are read models that aggregate published data. Media storage is accessed through adapters, with each owning service authorizing and recording its media associations.

Before enabling payment capture, enforce one accepted capture per order across attempts. Reconcile any second successful capture with the provider and record the reversal against its originating attempt. Include tests for a late success after retry and for refunds scoped to one boutique. Refund authority requires a recorded commercial decision.
