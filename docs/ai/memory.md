# MODA AI memory

- Record work that cannot proceed in its GitHub issue with the specific dependency, evidence needed, responsible role and next action. Keep working on independent tasks and push each coherent change as it is ready. Follow [issue handling](github-workflow.md#blocked-issue-handling).

- Treat pending CI, missing local tools and external approvals as dependencies of the affected action. Continue available work and pushes. Report an overall blocker only after checking that no authorized independent action remains.

- The owner requests uninterrupted progress. Avoid setting the overall goal to blocked for routine CI delays, missing tools, review queues or individual issue dependencies. Reserve escalation for critical risks or a genuine inability to perform any authorized work. Record the affected issue and recovery action, then continue everything else.

- Follow the [CI/CD rules](ci-cd.md) for verification, workflow changes, deployment and release work. Record checks and blockers in the pull request.

- Use Terra with light reasoning as the main agent. Terra owns day-to-day planning, integration, and final verification.
- Delegate basic, well-scoped tasks to Luna sub-agents with max reasoning. This includes issue triage, focused edits, and targeted checks.
- Use Sol with light reasoning as the master model. Consult Sol sparingly for difficult planning decisions or when a second opinion would materially help.
- Versioning is mandatory for every published release candidate and release. After checks pass and the intended commit is on `main`, create and push a unique annotated SemVer tag, then publish its GitHub Release notes. Use incrementing `v0.x.y-rc.N` tags during initial development; never move, delete, or reuse a published tag. If a branch preview already has an RC tag, issue the merged commit a new RC number. Follow the exact verification steps in [GitHub workflow](github-workflow.md).

- Write repository documentation, code, skill instructions, and committed artifacts in English. Customer-facing localized content may use another language when requested or required by an approved localization decision.
- Use the recorded source for shared static resources. Import brand artwork from [marketing/brand](../../marketing/brand/README.md) in software and include it in builds. Keep runtime business data in its owning service and read it through the service API.
- For business, customer, growth, commercial operations, or finance work, use the skill-based roles in [ai-team](../../ai-team/README.md). Invoke the needed skill in the current AI runtime; do not create separate autonomous agents for these roles.
