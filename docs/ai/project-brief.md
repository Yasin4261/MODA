# MODA project brief

MODA is a multi-seller e-commerce marketplace for boutiques with prices in TRY. The initial experience lets shoppers browse a shared catalog and compare offers from different sellers. MODA admins create, edit, and publish shared product pages and variants. Boutique sellers attach offers to published variants and manage their own prices and stock. The fulfillment ownership model is open. A customer checkout groups items from several sellers into a single customer order with one seller order per seller.

MODA has three user roles: Customer, Seller, and Admin. The [security plan](security.md#user-roles) defines their access.

The starter uses ASP.NET Core, React with TypeScript, PostgreSQL, and Docker Compose. The target design is [hexagonal microservices](architecture.md). The first milestone supports Admin publishing, independent boutique offers and customer search with PostgreSQL persistence. The [database plan](../../README.md#postgresql-database-plan) describes the persistence model.

Admin approval and timed reservations are implemented on the boutique milestone branch. The next commercial gate is the first paid, fulfilled and reconcilable two-boutique order. Confirm delivery fees, payment provider, refund authority and settlement timing against the [launch roadmap](roadmap.md).

The initial acquisition channel is Instagram and TikTok boutiques. A shopper should be able to open a boutique's shared product link on a phone, recognize the exact item, choose a fitting size and see the selling boutique through delivery and return. Group offers only for a verified identical product and variant. A visually similar dress from another maker needs its own product page. See the [pilot economics and assortment](decisions.md#social-boutique-pilot-proposal-13-december-2026).
