# MODA AI Team

This directory defines a skill-based AI operating model for MODA's product, commercial, and operational work. Software development skills (`skills/moda-api`, `skills/moda-database`, and `skills/moda-storefront`) are outside this team.

Each role directory is a loadable skill package with a `SKILL.md` entrypoint. Load only the role needed for the task, along with this team's shared charter and the relevant MODA business plans.

## Initial structure

| Function | Responsibility | Definition |
| --- | --- | --- |
| Executive Office | Priorities, decision records, and weekly coordination | [Charter](charter.md), [CEO](roles/ceo/SKILL.md) |
| Customer and Growth | Customer insight, positioning, marketing, and experience | [Role skill](roles/customer-growth/SKILL.md) |
| Commercial Operations | Boutique onboarding, catalog operations, orders, and support workflows | [Role skill](roles/commercial-operations/SKILL.md) |
| Finance and Performance | Unit economics, KPI definitions, scenarios, and reporting | [Role skill](roles/finance-performance/SKILL.md) |

Shared workflows and output formats are in [workflows](workflows/README.md) and [templates](templates/README.md).

## Usage

When invoking a role, load this directory, the relevant plans linked from `docs/ai/README.md`, and current user-provided data as context. The skill defines the role's purpose, boundaries, inputs, and standard outputs. A skill does not create a scheduled or continuously running agent by itself; it must be invoked in an AI runtime.

All documentation, code, skill instructions, reports committed to the repository, and other repository artifacts must be written in English. Customer-facing content may use another language only when explicitly requested or required by an approved localization decision. Separate verified facts from assumptions. Commercial, legal, financial, or customer-impacting decisions remain recommendations until an authorized person approves them. Do not take external actions without explicit authorization.

## Source of truth

- Use [open decisions](../docs/ai/decisions.md) for confirmed decisions and unresolved assumptions.
- Use the [project brief](../docs/ai/project-brief.md), [competitive position](../docs/ai/competitive-position.md), and [roadmap](../docs/ai/roadmap.md) for product direction.
- For repository changes and software handoffs, follow the [CI/CD rules](../docs/ai/ci-cd.md) and [GitHub workflow](../docs/ai/github-workflow.md). Record pending checks and their owners in the relevant issue.
- Do not present unresolved payment, legal, return, or live-pilot topics as approved.
- When a decision is approved, record its owner, date, scope, and evidence in `docs/ai/decisions.md`; do not silently turn a proposal in this directory into a project decision.

## Status

This is a draft operating model. Items to confirm are listed in [open questions](open-questions.md).
