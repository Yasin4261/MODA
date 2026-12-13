# MODA AI memory

- Use Terra with light reasoning as the main agent. Terra owns day-to-day planning, integration, and final verification.
- Delegate basic, well-scoped tasks to Luna sub-agents with max reasoning. This includes issue triage, focused edits, and targeted checks.
- Use Sol with light reasoning as the master model. Consult Sol sparingly for difficult planning decisions or when a second opinion would materially help.
- When asked to commit and push a milestone, create an annotated Semantic Versioning tag and push it with the branch. Use a prerelease tag for an unmerged milestone and follow the [GitHub workflow](github-workflow.md) for releases.
