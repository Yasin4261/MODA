# Delivery and verification

Use the [CI/CD rules](ci-cd.md) when changing checks or preparing a deployment.

| Stage | Evidence |
| --- | --- |
| Feature brief | Actor, workflow, acceptance examples, data changes, permissions, and ownership of open decisions. |
| Pull request | Build the API and frontend, validate Compose configuration, and run tests for changed business rules. Keep sensitive fixtures synthetic. |
| Integration | Build each changed service and run its domain and adapter tests. Use PostgreSQL for migration, stock contention and idempotency checks. Test API and event contracts, duplicate messages and recovery after a service restart. Use provider test environments for payment and shipping. |
| Staging | Exercise browse, seller offer management, multi-seller checkout, failed payment recovery, shipment, return and refund as those features become available. Test role boundaries and mobile accessibility. |
| Production readiness | Verify deployment and data recovery, alerts, operational ownership, provider credentials and reconciliation, and launch-specific privacy and support processes. |

Deploy an immutable build through staging into production. In Staging or Production, wait for all seven service-owned databases to become healthy, build the service images, run each image once with only `--migrate`, and start application services only after every migration command succeeds. Normal non-Development startup requires exact equality between recorded and packaged migration filenames and applies no DDL. An older image therefore fails closed if the database records newer migration files. The migrator exits before service keys, Identity seed logic, background workers, or HTTP hosting are initialized. If a migration fails, stop the rollout; its service transaction is rolled back, while earlier independent databases may already be migrated. Continue with a compatible fix-forward release, or restore the previous application together with its matching verified database snapshot; do not roll back the application alone.

Tag every release candidate and release with a unique annotated SemVer tag on the exact merged commit; publish matching GitHub Release notes and verify the remote tag target. Never retarget a published tag. Run smoke checks after deployment and retain the previous compatible application image. If a migration changes data irreversibly, validate recovery and document the recovery decision before release.

Monitor API failures and latency, checkout conversion, stock reservation expiry, failed webhook delivery, payment reconciliation discrepancies, and worker backlog. See [observability](observability.md) for opt-in OpenTelemetry metrics/traces and candidate alert signals. Assign owners for incident response and seller and customer support. Set recovery and capacity targets after launch scope and expected volume are confirmed.

## December 2026 pilot review

Host Chrome against an isolated Compose build of the reviewed milestone passed the two-boutique catalog and checkout journeys. The checkout run covered repeat submission, reservation expiry and two customers competing for the final unit. On the local Docker VM, running the browser outside the container and limiting the isolated .NET services to two processors with workstation GC allowed the run to finish after memory pressure interrupted an earlier attempt. These are verification-environment settings.

CI keeps reservation expiry short (8 seconds) while running checkout-expiry coverage. Before the longer payment retry, seller-suspension and callback-replay journey, it recreates only Inventory with a 300-second reservation TTL. Keep this separation: setting the longer value on the browser-test container does not change the already-running Inventory service, and lengthening the initial hold would weaken the fast expiry test. The settlement journey runs after the payment journey and reports every captured attempt in the weekly window, so its assertions include both synthetic payment fixtures rather than treating the report as order-scoped.

For the changed product detail, the production frontend build passed. The default Nginx route returned two boutique offers at 320, 768 and 1440 pixels. Separate browser fixtures covered multi-photo navigation, missing images, size selection and sold-out offers. The full checkout pass used the baseline frontend image. Run the updated catalog and checkout journey scripts together on a clean CI stack when integrating the UI changes.

## Liveness and database readiness

`/health` reports whether an ASP.NET Core service process can respond. `/ready` runs a bounded `SELECT 1` through that service's `NpgsqlDataSource`; a database outage makes readiness fail while liveness remains healthy. The probe is cancellation-aware and must not wait on downstream HTTP services. Compose app healthchecks use `/ready`.

The Compose service-to-database mapping is `api` → `db`, `checkout` → `checkout-db`, `identity` → `identity-db`, `inventory` → `inventory-db`, `payments` → `payments-db`, `fulfillment` → `fulfillment-db`, and `promotions` → `promotions-db`. The focused browser-container check is:

```sh
docker compose run --rm --entrypoint node catalog-test readiness.mjs checkout healthy
docker compose stop checkout-db
docker compose run --rm --entrypoint node catalog-test readiness.mjs checkout down
docker compose up -d --wait checkout-db
docker compose run --rm --entrypoint node catalog-test readiness.mjs checkout recovered
```

Replace `checkout` and `checkout-db` with a matching service/database pair from the mapping. Keep this failure-injection check isolated to one service database at a time; it does not require provider credentials.
