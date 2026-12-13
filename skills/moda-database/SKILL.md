---
name: moda-database
description: Design, implement, or review MODA PostgreSQL schemas and migrations for catalog, inventory, checkout, and fulfillment.
---

# MODA database

- Read the [PostgreSQL database plan](../../README.md#postgresql-database-plan) for entities, invariants, and migration sequence. Inspect the API and any existing migrations before assuming an entity already exists.
- Run migrations for the owning service database. Store references to other services as IDs and apply foreign keys only within the service boundary.
- When adding persistence, encode seller ownership in keys or constraints where relationships cross fulfillment records. Define uniqueness, money precision, and quantity constraints alongside the relevant tables.
- For checkout changes, check concurrent stock reservation, repeated checkout requests, and payment event replay against PostgreSQL. Verify that expired or released reservations cannot be consumed silently.
- Use the Compose `db` service for PostgreSQL checks. When adding a migration, verify it on a clean database and on the previous schema when one exists. Use a disposable database for destructive experiments.
