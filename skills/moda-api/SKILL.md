---
name: moda-api
description: Implement or review ASP.NET Core endpoints and JSON contracts for the MODA marketplace.
---

# MODA API

- Read the [hexagonal microservice plan](../../docs/ai/architecture.md) to identify the owning service. Keep domain and application code independent of HTTP, persistence and messaging adapters.
- For the existing starter, begin in `backend/Moda.Api/Program.cs`. Catalog reads PostgreSQL through ICatalog and aggregates current offers through IInventory.
- Trace any response shape change to its React consumers in `frontend/src`. Storefront traffic uses relative `/api/` paths through Vite in development and Nginx in Compose.
- Preserve the distinction between the shared product variant and the seller offer. Keep seller-specific price, stock, and fulfillment behavior on seller-owned records.
- Rebuild with `docker compose up --build -d api`. Check the affected route on port 5080 and through port 5173 when the storefront consumes it. For a lookup endpoint, verify both a known ID or slug and a missing one.
