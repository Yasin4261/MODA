# OpenAPI contracts

The gateway owns the public API contract. Each service owns its internal contract and the wire types it exposes to other services. Internal documents include service-facing routes used by the gateway, including routes whose paths mirror public gateway paths. The gateway also owns its catalog and promotions integration routes.

## Discovering contracts

In the local Development Compose stack, the gateway serves `/openapi/public.json` and `/openapi/internal.json`. Each private service serves `/openapi/internal.json` on its Compose network address. Service documents require the existing service key. OpenAPI endpoints are available only in Development. Do not expose service keys to browsers or publish internal documents as public API documentation.

Endpoints are excluded by default. Register supported routes through an audience-marked route group in `Program.cs`, or pass that group to endpoint registration helpers. Explicitly override the audience for development tools, simulations, denied-read probes and other unsupported routes. Keep service secrets, webhook secrets and credentials out of metadata and examples.

## Verification and publication

CI collects all nine documents after starting the Compose stack, verifies required routes and audience exclusions, and uploads `openapi-<commit SHA>` containing `contracts.json`. The bundle format has a `formatVersion` and a `documents` map. Download the artifact from the corresponding GitHub Actions run. Artifacts are retained for 90 days. If the base artifact has expired, rerun the successful main CI workflow for that commit before reviewing a change.

Pull requests compare their generated documents with the successful CI artifact for the base commit. Stacked pull requests may use the successful pull-request run for the exact base head. Pushes compare against the previous main commit. The first commit introducing contracts establishes the baseline. Removed operations and changes to existing operation schemas, parameters, responses or security are reported as potentially breaking. New operations are allowed. The comparison is conservative about schema changes, including changes that might be compatible for some clients.

Run the comparison locally after collecting two bundles with `node tests/openapi-compatibility.mjs BASE.json CURRENT.json BASE_COMMIT`. For an intentional breaking change, record the exact base SHA, tracking issue and reason in `docs/ai/openapi-breaking-changes.json`, using an entry with `baseCommit`, `issue` and `reason`. Review affected consumers and coordinate the migration before approving the exception. Remove obsolete exceptions after the change reaches main.

## Ownership and changes

Service owners update endpoint metadata and request or response types with their implementation. Gateway owners update public routes and proxy behavior. Review both sides of each changed contract, run the integrated tests, and publish a new release tag according to the [GitHub workflow](github-workflow.md). OpenAPI describes the registered wire surface. Runtime authorization, validation and error behavior remain covered by integration tests.
