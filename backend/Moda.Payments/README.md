# Payments service

Payments owns local payment attempts, seller split snapshots and event deduplication. The first implementation is a provider-neutral local sandbox. It never calls iyzico, PayTR or ZiraatPay and has no live charge, refund or seller payout route.

Checkout creates an attempt only from its stored order total, currency and seller order subtotals. Inventory stock remains reserved until a valid, signed capture event is accepted; then Checkout asks Inventory to consume the reservation and marks the customer order and its seller orders confirmed. Attempts and events persist in the separate `payments` PostgreSQL database. Attempt keys and provider event IDs are idempotent.

The local capture action is available to the owning signed-in customer only through Checkout, and only when both Checkout and Payments run in `Development` with `PaymentSimulatorEnabled=true`. Both services refuse to start with the simulator enabled in other environments. Signed event tests use the internal service endpoint and a synthetic local webhook secret. Change the default local service keys and webhook secret before sharing an environment.

The pilot commercial assumptions remain explicit: MODA commission is 0% for the first 12 months from live launch; no provider has been selected; seller shipment and tracking remain seller-owned; return requests enter through MODA; weekly settlement is simulated. The current schema stores a zero commission split for simulation. It does not calculate provider fees, delivery charges, taxes, live seller balances, or payout eligibility.

The report-only weekly settlement simulation uses captured seller splits and an exact Monday–Sunday `Europe/Istanbul` date window. It persists one immutable snapshot per date window, reports gross TRY by seller and order, applies the 0% first-year pilot assumption, and flags orders that have any Fulfillment return request for human review. A failed Fulfillment lookup blocks creation. The response explicitly says fees were not calculated or deducted and no money transfer occurred. It is not a payout balance, return decision, refund, or settlement batch. Its Admin routes require the global `payments.settlements.simulate` capability.

All `/internal/v1/admin/**` Payments routes require both `X-Service-Key` and `X-Moda-Payments-Admin-Key`. Compose maps `PAYMENTS_ADMIN_KEY` to a separate `PaymentsAdminKey`; supply a value of at least 32 UTF-8 bytes outside Development. It must differ from `PAYMENTS_KEY`/`ServiceKey` and is provided only to API and Payments. The local Compose default works only in Development and is rejected elsewhere. Checkout and `catalog-test` receive only the shared `PAYMENTS_KEY`.

`GET /api/v1/admin/payment-exceptions` is a separate read-only path for local-simulator attempts in `reconciliation_required`. The gateway authenticates the session, requires the global `payments.reconciliation.read` capability, an opaque ASCII case reference, and the allowlisted `late_capture_review` reason code for successful reads. Denials persist only server-selected reason codes; caller-supplied reason text is ignored. Payments checks both credentials and the exact capability, bounds and orders pages deterministically, returns no customer contact data or seller splits, and persists successful reads and authenticated denied reads in the Payments database. Anonymous requests receive `401` at the gateway and do not create Payments audit writes. Each API process limits this endpoint to ten authenticated reads per minute per verified account ID; use a shared limiter before running multiple API replicas. The Admin form warns staff not to place customer or payment data in the case reference. It cannot capture, refund, release, decide a return, or pay out funds. The Payments audit retention and deletion schedule is not approved and must be decided before production. Provider-specific exception handling remains disabled until #18 decisions and provider terms are approved.

Migration `007_payment_exception_reason_codes.sql` upgrades the original `006` free-text audit schema and also tolerates an interim `reason_code` schema. Because `006` allowed any length-bounded case reference, `007` replaces every historical reference with `legacy-case` and every legacy reason with a safe code before installing the allowlist and opaque-reference constraints. `PaymentsMigrations.Apply` runs migration files in filename order inside one database transaction. The payment exception integration journey executes `007` against a rollback-only legacy fixture containing valid-looking order/card text, then verifies the final column, both checks, and removal of the old sensitive values.

The Payments service requires `FulfillmentUrl` and `FulfillmentKey` so it can fail closed while checking return requests. The gateway must validate the Admin grant and forward the Admin subject and capability headers; the Payments service still requires its internal service key.

Run the integrated checks from the repository root after `docker compose up --build -d --wait`:

```sh
docker compose run --rm --entrypoint node catalog-test payments.mjs
docker compose run --rm --entrypoint node catalog-test payment-exceptions.mjs
docker compose restart payments
docker compose up -d --wait
docker compose run --rm --entrypoint node catalog-test payments-restart.mjs
```
