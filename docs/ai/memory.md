# MODA AI memory

- Use Terra with light reasoning as the main agent. Terra owns day-to-day planning, integration, and final verification.
- Delegate basic, well-scoped tasks to Luna sub-agents with max reasoning. This includes issue triage, focused edits, and targeted checks.
- Use Sol with light reasoning as the master model. Consult Sol sparingly for difficult planning decisions or when a second opinion would materially help.
- Versioning is mandatory for every published release candidate and release. After checks pass and the intended commit is on `main`, create and push a unique annotated SemVer tag, then publish its GitHub Release notes. Use incrementing `v0.x.y-rc.N` tags during initial development; never move, delete, or reuse a published tag. If a branch preview already has an RC tag, issue the merged commit a new RC number. Follow the exact verification steps in [GitHub workflow](github-workflow.md).
