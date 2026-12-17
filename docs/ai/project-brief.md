# MODA project brief

MODA is a shopping marketplace exclusively for boutiques, with a customer experience inspired by broad marketplaces such as Trendyol and Hepsiburada. Customers discover products by category, search and browse boutique collections, and buy in TRY. Comparing offers for the same product is not a product priority or a requirement for discovery. MODA admins create, edit, and publish shared product pages and variants. Boutique sellers manage their own offers, prices and stock. A customer checkout can group items from several boutiques into one order, with a separate seller order for each boutique.

MODA has three user roles: Customer, Seller, and Admin. The [security plan](security.md#user-roles) defines their access.

The starter uses ASP.NET Core, React with TypeScript, PostgreSQL, and Docker Compose. The target design is [hexagonal microservices](architecture.md). The first milestone supports Admin publishing, independent boutique offers and customer search with PostgreSQL persistence. The [database plan](../../README.md#postgresql-database-plan) describes the persistence model.

Admin approval and timed reservations are implemented on the boutique milestone branch. The next commercial gate is the first paid, fulfilled and reconcilable two-boutique order. Confirm delivery fees, payment provider, refund authority and settlement timing against the [launch roadmap](roadmap.md).

Instagram and TikTok are potential acquisition channels for the boutique pilot. Shoppers should also be able to discover products directly on MODA. A shopper opening a shared link should recognize the item, choose a size and see the selling boutique through delivery and return. Group offers only for a verified identical product and variant. See the [pilot economics and assortment](decisions.md#social-boutique-pilot-proposal-13-december-2026).
