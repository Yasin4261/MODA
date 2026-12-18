# End-to-end MODA plan

Use the [project brief](project-brief.md) and [open decisions](decisions.md) to agree on launch scope. The [launch roadmap](roadmap.md) separates implemented behavior from the next release gates. The [social boutique pilot](decisions.md#social-boutique-pilot-proposal-13-december-2026) records the proposed assortment, commercial model and validation criteria.

| Area | Plan |
| --- | --- |
| Admin operations, permissions and forecasting | [Admin features](admin.md) |
| Routes, roles and API delivery sequence | [API plan](api.md) |
| OpenAPI ownership, compatibility and artifacts | [OpenAPI contracts](openapi.md) |
| System design and integrations | [Software architecture](architecture.md) |
| Schema, transactions and migrations | [Database design](database.md) |
| Identity, seller isolation and payment security | [Security plan](security.md) |
| Customer, seller and admin experience | [UI and UX plan](ui-ux.md) and [responsive design guidance](ui/responsive-design.md) |
| Cart, quote, order and stock reservation milestone | [Checkout milestone contracts](checkout-milestone.md) |
| Delivery totals, payment attempts and late confirmations | [Proposed payment contract](payment-milestone.md) |
| Issues, branching, pull requests and releases | [GitHub workflow](github-workflow.md) |
| CI/CD checks, deployment and recovery rules | [CI/CD rules](ci-cd.md) |
| Testing, release and operations | [Delivery and verification](delivery.md) |
| Metrics, tracing and telemetry safety | [Observability](observability.md) |
| Implementation order and acceptance | [Roadmap](roadmap.md) |
| Market position and social-boutique pilot | [Competitive position](competitive-position.md) |
| Synthetic share-link contract and external pilot gates | [Social campaigns](social-campaigns.md) |
| Boutique onboarding, rehearsal and evidence checklist | [Boutique pilot operations](boutique-pilot-runbook.md) |

For each increment, confirm the decisions it depends on, describe its acceptance examples in the [task template](task-template.md), and consult the relevant skill in [AGENTS.md](../../AGENTS.md) before writing application code.

Version tags are a required release gate. Use the immutable annotated tag and GitHub Release procedure in [GitHub workflow](github-workflow.md) for every candidate and release.
