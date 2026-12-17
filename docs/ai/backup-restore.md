# Database backup and restore rehearsal

Issue [#68](https://github.com/Yasin4261/MODA/issues/68) adds a synthetic restore rehearsal for each service-owned PostgreSQL database. It verifies that `pg_dump` restores a marker row, starts the matching application image against the restored database, checks `/ready`, and reads a representative domain record through an existing service endpoint. The rehearsal uses only synthetic data from the Compose journey suite. It is not a retained backup, a point-in-time recovery system, or a production recovery drill.

## Compose database mapping

The script uses the PostgreSQL service names, initial database names, and owners from the root `compose.yaml`:

| Compose service | Database | Local Compose owner |
| --- | --- | --- |
| `db` | `moda` | `moda` |
| `inventory-db` | `inventory` | `inventory` |
| `identity-db` | `identity` | `identity` |
| `checkout-db` | `checkout` | `checkout` |
| `payments-db` | `payments` | `payments` |
| `fulfillment-db` | `fulfillment` | `fulfillment` |
| `promotions-db` | `promotions` | `promotions` |
| `engagement-db` | `engagement` | `engagement` |

Each container supplies its own `POSTGRES_DB`, `POSTGRES_USER`, and `POSTGRES_PASSWORD`. The rehearsal checks that the live values match this mapping and refuses application containers whose runtime environment is not Development.

## Run the synthetic rehearsal

Use a fresh, isolated Compose project for each rehearsal. The script requires a unique `COMPOSE_PROJECT_NAME` beginning with `moda-backup-restore-`, `MODA_BACKUP_RESTORE_CONFIRM_SYNTHETIC_ONLY=YES`, and `MODA_BACKUP_RESTORE_STARTED_AT_EPOCH` captured before that project's `docker compose up`. Since Docker reports volume creation timestamps at whole-second precision, wait at least two seconds after capturing the epoch before starting the project; the script then rejects every volume whose timestamp is not strictly later. Set the project name to an unused suffix for each run, and set the confirmation only when every source database contains synthetic Development data. The rehearsal verifies all eight source database containers belong to that exact Compose project and each has exactly its expected named volume at `/var/lib/postgresql/data`. It rejects bind mounts, anonymous volumes, extra mounts, mismatched Compose volume labels, and volumes not created strictly after the recorded Compose start time. This also prevents a reused old project volume from being rehearsed when the timestamp is captured correctly. The project name gives the run separate database volumes; choose unused loopback ports if another Compose project is running. The rehearsal requires the shared `/teststate` fixture files produced by the synthetic Compose journeys: `product-details-social.json`, `social-links.json`, and `pilot-restart.json`. A fresh `docker compose up` alone does not create these files. Run the existing journey suite first, including `favorites.mjs` to seed the synthetic Engagement record; in CI, place this rehearsal after `payments-restart.mjs`. The script checks fixture presence before changing any source database and fails closed when a fixture is missing.

```sh
export COMPOSE_PROJECT_NAME="moda-backup-restore-$(date -u +%Y%m%d%H%M%S)-$$"
export MODA_BACKUP_RESTORE_CONFIRM_SYNTHETIC_ONLY=YES
export MODA_BACKUP_RESTORE_STARTED_AT_EPOCH="$(date -u +%s)"
# Docker volume timestamps are whole-second; preserve a two-second gap for the strict freshness check.
sleep 2
export STOREFRONT_PORT=5174
export CATALOG_PORT=5081
export MODA_MAIL_PORT=8026
docker compose up --build -d
docker compose build catalog-test
# Populate the shared fixtures with the synthetic Compose journey suite.
docker compose run --rm catalog-test
bash tests/backup-restore.sh
docker compose --project-name "$COMPOSE_PROJECT_NAME" down --volumes
```

In GitHub Actions, set the following at the Compose job level so stack startup, journey fixtures, rehearsal, and teardown all use the same isolated project:

```yaml
COMPOSE_PROJECT_NAME: moda-backup-restore-${{ github.run_id }}-${{ github.run_attempt }}
MODA_BACKUP_RESTORE_CONFIRM_SYNTHETIC_ONLY: YES
```

Immediately before the CI step that runs `docker compose up`, capture the epoch in the job environment so all later journey and rehearsal steps inherit it:

```sh
echo "MODA_BACKUP_RESTORE_STARTED_AT_EPOCH=$(date -u +%s)" >> "$GITHUB_ENV"
```

Use a new project suffix for every local run. Before `down --volumes`, verify that `COMPOSE_PROJECT_NAME` still names the intended `moda-backup-restore-*` project; the command deletes that project's volumes.

The service-specific row reads use these existing endpoints and fixtures:

| Temporary app | Existing endpoint | Synthetic fixture | Read assertion |
| --- | --- | --- | --- |
| Catalog API | `POST /internal/v1/catalog/variants` with the Checkout service key | `product-details-social.json` | Both published S/M variant IDs and labels are returned. |
| Inventory | `POST /internal/v1/offers/lookup` with the Inventory service key | `product-details-social.json` | The four Deniz/Kiyi S/M offer IDs and their variant/seller IDs are returned. |
| Identity | `POST /internal/sellers/active` with the Identity service key | Approved `deniz` and `kiyi` seller rows | Both IDs are returned. The script confirms the rows exist in the restored DB before app startup, since Development startup also seeds these accounts. |
| Checkout | `POST /internal/v1/campaign-conversions` with the dedicated Checkout Promotions key | `social-links.json` | Campaign counts and purchased-boutique counts match the captured synthetic checkout. |
| Payments | `GET /internal/v1/attempts/{attemptId}` with the Payments service key | `pilot-restart.json` | The captured attempt belongs to the expected order and includes both seller-order splits. |
| Fulfillment | `GET /internal/v1/orders/{orderId}/return-review`, then paginated `GET /internal/v1/admin/return-requests` with Fulfillment service and Admin keys | `pilot-restart.json` | The app confirms a return exists for the confirmed order, then finds the exact `returnRequestId` and order ID in the restored synthetic return queue. The audited queue read affects only the temporary restored database. |
| Promotions | Paginated `GET /internal/v1/sellers/deniz/share-links` with the Promotions service key | `social-links.json` and `product-details-social.json` | The persisted share link, product/offer IDs, category snapshot, and S/M fit aggregates match; raw campaign code remains unavailable. |

The script streams a custom-format `pg_dump` directly into `pg_restore` for a uniquely named temporary database in the same PostgreSQL container, verifies a marker row, and then starts the matching Compose app with `ConnectionStrings__Store` redirected to that database. It waits up to 45 seconds for `GET /ready` to return HTTP 200 on an ephemeral loopback-only port. A temporary `catalog-test` container calls the app by its Compose-network IP to exercise the row-read endpoint. The Checkout probe overrides `InventoryUrl` to a closed loopback port because its background reservation worker could otherwise send copied pending work to the live Inventory service. This does not affect the Checkout aggregate read. The Identity probe overrides `DataProtection__KeyPath` to container-local `/tmp`, so it cannot write keys to the Compose `identity-keys` volume. Apps are stopped and removed before their restored database is dropped; the test client is automatically removed after each read. The apps run with Development configuration, so startup migrations and Identity demo seeding affect only the isolated restored copy.

The database password must use letters, numbers, dots, underscores, or hyphens for the temporary connection string; the script fails closed for other password formats. It writes no dump files and does not log passwords, connection strings, campaign codes, customer details, or restored rows. An exit trap stops/removes temporary app containers and removes temporary databases and marker schemas on normal exit and handled `INT`, `TERM`, or `HUP` signals; cleanup failures are reported without database contents. A forced termination or host failure can bypass the trap, so `docker compose --project-name "$COMPOSE_PROJECT_NAME" down --volumes` removes leftover rehearsal data. Verify the variable still names this run's unique project before running teardown; it deletes that project's volumes.

The restore copy temporarily contains the full source database. Run this only against fresh synthetic Development volumes, even though the script rejects Staging and Production application environments. Do not run it against a developer database that contains real customer or seller data.

This rehearsal validates dump and restore on the same PostgreSQL image and host, and confirms that each app image can read a synthetic representative record from its restored copy through an existing service endpoint. It does not prove that backups are encrypted, retained, stored off-host, restorable on a different PostgreSQL version, or consistent across a live marketplace.

## Production backup and recovery procedure

Before a production recovery:

1. Assign an authorized operations owner. Pause writes and background workers long enough to establish one recovery point across all eight databases, or use a database-provider snapshot mechanism that guarantees a coordinated point. Service databases are independent, so unrelated per-database dump times can restore inconsistent order, payment, inventory, identity, and fulfillment state.
2. Select a verified backup set and confirm its checksum and encryption key are available. Retrieve credentials through the approved secret manager. Use a dedicated least-privilege backup identity with the required table and sequence access; do not expose credentials in shell tracing, command output, CI artifacts, or support tickets.
3. Restore each database to a new isolated database with `pg_restore --exit-on-error --no-owner --no-privileges`. Keep the original databases untouched. Verify migration history, required constraints, representative record counts and cross-service references using restricted checks that do not print customer data.
4. Start the compatible application images against the restored databases in an isolated environment, run service and storefront smoke checks, then switch the connection configuration during an approved recovery window. Resume writes only after the owner confirms the restored services and their cross-service state.
5. Retain the original databases in a protected, read-only state until recovery is accepted. If the restored point is unsuitable, do not overwrite it with an assumed down migration; choose a later backup or an explicitly reviewed forward repair.

Production dumps contain sensitive account, address, order, audit and payment metadata. Encrypt backup data in transit and at rest with an approved managed key service. Keep key access separate from backup storage access, restrict decryption to the recovery role, and rehearse key retrieval and rotation. Never upload unencrypted database archives to repository or CI artifacts.

Production recovery remains gated on an operations owner deciding backup frequency and restore cadence, service and marketplace RPO/RTO targets, retention and deletion periods, storage region, key custody and rotation, access approval, and who can authorize a restore. No retention duration or recovery target is approved by this document.
