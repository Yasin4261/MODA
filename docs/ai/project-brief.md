# MODA project brief

MODA is a multi-seller e-commerce marketplace for boutiques with prices in TRY. The initial experience lets shoppers browse a shared catalog and compare offers from different sellers. MODA admins create, edit, and publish shared product pages and variants. Boutique sellers attach offers to published variants and manage their own prices and stock. The fulfillment ownership model is open. A customer checkout groups items from several sellers into a single customer order with one seller order per seller.

MODA has three user roles: Customer, Seller, and Admin. The [security plan](security.md#user-roles) defines their access.

The starter uses ASP.NET Core, React with TypeScript, PostgreSQL, and Docker Compose. The target design is [hexagonal microservices](architecture.md). The first milestone supports Admin publishing, independent boutique offers and customer search with PostgreSQL persistence. The [database plan](../../README.md#postgresql-database-plan) describes the persistence model.

Before implementing checkout, decide how sellers are approved, which payment provider to use, when inventory reservations expire, and what triggers seller settlement. These decisions can remain open while building the catalog.
