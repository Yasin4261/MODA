# CI/CD rules

## Continuous integration

- Run the affected checks locally before opening or updating a pull request. Review the [CI workflow](../../.github/workflows/ci.yml) for the full integration sequence and wait for required checks on the latest commit before merging.
- Validate Compose configuration and build the stack with `docker compose up --build -d`, then inspect `docker compose ps`. Check storefront and API integration through `http://localhost:5173` and API liveness at `http://localhost:5080/health`.
- Run relevant business-rule, PostgreSQL, authorization and browser journey tests. For service tests, use the isolated [service test procedure](service-tests.md). Verify affected UI flows at mobile, tablet and desktop widths.
- Keep CI fixtures synthetic and credentials isolated. Never commit secrets or expose production credentials to pull-request jobs. Preserve least-privilege workflow permissions and clean up test stacks and volumes only when they are isolated test resources.
- Keep failure diagnostics useful without exposing secrets. Preserve readiness failure-injection isolation and the separate short checkout and longer payment reservation windows documented in [delivery](delivery.md).
- When changing a workflow, validate its configuration and exercise the affected paths. Document any checks that could not run and why.
- For stacked pull requests, compare OpenAPI against the successful CI artifact for the exact base head when a successful push run is unavailable. Require one unexpired contract artifact.
- Push coherent commits as they are ready while CI runs. Track pending checks on the pull request, continue independent work, and fix reported failures in follow-up commits. Required checks still apply before merging or releasing.

### Handling unavailable checks

- A queued, running, failed or unavailable check does not stop unrelated implementation or pushes. Record its run link, error and next action on the issue or pull request. Diagnose failures and rerun only when appropriate.
- When a local dependency is missing, run the checks that remain available and record the limitation. Never report an unrun check as passing. Resume the affected check when its dependency becomes available.
- Keep the overall task active while independent authorized work remains. External approvals and credentials restrict only the actions that need them. Use issue-level dependency notes and continue with other work.
- Do not mark the overall goal blocked for routine check failures, CI delays or missing local tools. Push available fixes and track unresolved checks. Escalate critical security, data-loss or permission risks before the affected action; preserve required merge and release gates.

## Continuous delivery

- Require reviewed pull requests and passing Compose smoke checks on `main`. Follow the [GitHub workflow](github-workflow.md) for squash merges, version selection and release notes.
- Promote the same immutable build through staging to production. Keep environment credentials in the deployment secret store and use environment-specific configuration. Require staging verification before production rollout.
- Start database services and wait for readiness, build service images, then run each service's `--migrate` command before starting application services. Stop rollout on any migration failure. Follow the [delivery recovery procedure](delivery.md) for partially migrated environments.
- Staging and Production startup requires the recorded migration filenames to exactly match the image. An older image fails against newer history even when the schema is additive. Restore the matching verified database snapshot with the previous image, or deploy a recovery image with the matching migration set. Assess data loss and compatibility before restoring.
- After deployment, run smoke and readiness checks and verify key customer, seller and admin flows. Retain the previous compatible image and verified backups. Roll back only after confirming schema compatibility; otherwise use a documented fix-forward or recovery plan.
- Publish each candidate and release with a unique annotated SemVer tag on the exact verified commit and matching GitHub Release notes. Verify the remote tag target. Never move, delete or reuse published tags.
- For automated candidate publication, add one new candidate notes file in the release pull request and squash merge it after review. The [release candidate workflow](../../.github/workflows/release-candidate.yml) publishes only after successful CI on the matching `main` commit. Follow the [GitHub workflow](github-workflow.md#automated-candidate-publication) for recovery if publication fails.

These are delivery requirements. The repository's current GitHub Actions workflow provides CI verification; deployment automation must be configured and verified separately before claiming an environment is deployed.
