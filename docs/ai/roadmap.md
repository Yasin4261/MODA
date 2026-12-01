# Implementation roadmap

| Increment | Scope | Acceptance |
| --- | --- | --- |
| First demonstrable milestone | Admin publishes two sizes, two approved boutiques list one size, and a Customer searches and compares their offers. Use local accounts and compose the read synchronously. | A clean checkout passes the Docker browser journey, an isolated stock edit survives restart, and a second seller cannot change it. |
| Catalog persistence within the first milestone | Introduce hexagonal Catalog and Offers and Inventory services, their owned PostgreSQL databases and development seed data. Preserve the existing storefront API through the edge. | On a fresh Compose database, the storefront displays a shared variant with two independently priced seller offers from PostgreSQL. |
| Seller catalog management | Add admin product editing and publishing, plus seller accounts, memberships, and offer management. | An admin can publish a product. A seller can attach and update its own offers. A seller cannot publish product pages or modify another seller’s offers. |
| Cart and checkout | Create a customer order, split it by seller, and coordinate reservations with the Offers and Inventory service. | A cart with two sellers creates two seller orders. Retrying checkout yields the same order, and competing checkouts cannot oversell. |
| Payment and fulfillment | Process provider events and track shipments, returns, refunds, and seller settlement. | Replayed payment events apply once. A seller can fulfill its own order. The actor authorized by the commercial decision can refund eligible items from that seller order. |

Prepare a feature brief with the [task template](task-template.md) before implementing each increment.

The [API plan](api.md) expands these increments into routes and includes follow-on work for favorites, reviews, live support, campaigns, discounts, and rewards.

See [Admin features](admin.md) for Admin workflows, route proposals, and release priorities.
