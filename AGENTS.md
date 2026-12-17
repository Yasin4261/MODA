# Working on MODA

MODA is a marketplace exclusively for boutiques. Prioritize marketplace browsing, search, checkout and order tracking. Comparing offers for identical products is outside current product priorities. The ASP.NET Core API lives in `backend/Moda.Api`, and the React and TypeScript storefront lives in `frontend`. Read the [README](README.md) for the Docker workflow and PostgreSQL schema plan.

## AI agent preferences

Follow the model and delegation preferences in [MODA AI memory](docs/ai/memory.md).

## Development workflow

- Follow the [hexagonal microservice plan](docs/ai/architecture.md) for new backend features. Keep service data ownership and port boundaries explicit.

- Use the [GitHub workflow](docs/ai/github-workflow.md) for issue tracking, branches, pull requests, testing, documentation, and releases.
- Follow the [CI/CD rules](docs/ai/ci-cd.md) for verification, deployment and recovery. Push independent work while recording pending checks on the relevant issue or pull request.
- Admins own shared product pages and variants. Boutique sellers manage their own offers, prices, and stock in TRY.

- Use Docker Compose from the repository root for integrated development. Start with `docker compose up --build -d` and inspect service status with `docker compose ps`.
- A storefront feature that consumes API data should be checked through the Nginx proxy at `http://localhost:5173`. The API also exposes `/health` directly on port 5080.
- Keep product variants, seller offers, and seller orders distinct. Treat the README schema plan as proposed until the relevant migrations exist.
- Make customer, seller, and admin interfaces responsive. Follow the [UI and UX guidance](docs/ai/ui/responsive-design.md) and verify affected flows at mobile, tablet, and desktop widths.
- Update both sides of an API contract when a feature changes it. Keep the React storefront build and the local Compose workflow usable.

## Repository skills

Read the relevant skill before starting work in its area.

| Task | Skill |
| --- | --- |
| ASP.NET Core endpoint or API contract | [moda-api](skills/moda-api/SKILL.md) |
| React storefront or UI integration | [moda-storefront](skills/moda-storefront/SKILL.md) |
| PostgreSQL schema, migrations, or checkout persistence | [moda-database](skills/moda-database/SKILL.md) |

Follow the [AI development workflow](docs/ai/README.md) before implementing a feature. It links the project brief, roadmap, and task template.

## AI business skills

For non-software product, customer, growth, commercial operations, or finance work, consult the relevant skill under [ai-team](ai-team/README.md). These business skills do not replace the repository's API, storefront, or database development skills. Keep all repository documentation, code, skill instructions, and other committed artifacts in English; customer-facing content may use another language when explicitly requested or approved for localization.
