---
name: moda-storefront
description: Build or review React storefront features and API integration for the MODA marketplace.
---

# MODA storefront

- Start in `frontend/src`. Check the ASP.NET Core endpoint and response shape before changing TypeScript types or API calls.
- Use relative `/api/` requests so the same UI can run behind Vite and Nginx. For fetched views, account for loading, empty, and failed requests.
- Import shared static assets from their recorded source location. The editorial logo lives in [marketing/brand](../../marketing/brand/README.md). Include the source in the container build and avoid maintaining a second copy in the storefront.
- Keep prices in integer minor units until formatting at the display boundary. Show each boutique as a separate catalog listing and keep the selected boutique visible on the product detail.
- Rebuild with `docker compose up --build -d storefront`. Verify the affected interaction on port 5173, including the API failure state when changing data fetching.

- Follow the [responsive UI and UX guidance](../../docs/ai/ui/responsive-design.md) for storefront and management interfaces. Verify affected flows on mobile, tablet, and desktop.
