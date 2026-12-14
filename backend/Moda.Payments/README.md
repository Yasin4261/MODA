# Payments service

Payments owns local payment attempts, seller split snapshots and event deduplication. The first implementation is a provider-neutral local sandbox. It never calls iyzico, PayTR or ZiraatPay and has no live charge, refund or seller payout route.

Checkout creates an attempt only from its stored order total, currency and seller order subtotals. Inventory stock remains reserved until a valid, signed capture event is accepted; then Checkout asks Inventory to consume the reservation and marks the customer order and its seller orders confirmed. Attempts and events persist in the separate `payments` PostgreSQL database. Attempt keys and provider event IDs are idempotent.

The local capture action is available to the owning signed-in customer only through Checkout, and only when both Checkout and Payments run in `Development` with `PaymentSimulatorEnabled=true`. Both services refuse to start with the simulator enabled in other environments. Signed event tests use the internal service endpoint and a synthetic local webhook secret. Change the default local service keys and webhook secret before sharing an environment.

The pilot commercial assumptions remain explicit: MODA commission is 0% for the first 12 months from live launch; no provider has been selected; seller shipment and tracking remain seller-owned; return requests enter through MODA; weekly settlement is simulated. The current schema stores a zero commission split for simulation. It does not calculate provider fees, delivery charges, taxes, live seller balances, or payout eligibility.

The report-only weekly settlement simulation uses captured seller splits and an exact Monday–Sunday `Europe/Istanbul` date window. It persists one immutable snapshot per date window, reports gross TRY by seller and order, applies the 0% first-year pilot assumption, and flags orders that have any Fulfillment return request for human review. A failed Fulfillment lookup blocks creation. The response explicitly says fees were not calculated or deducted and no money transfer occurred. It is not a payout balance, return decision, refund, or settlement batch. The Admin-only internal routes will be exposed by the API gateway after the `payments.settlements.simulate` capability is registered.

The Payments service requires `FulfillmentUrl` and `FulfillmentKey` so it can fail closed while checking return requests. The gateway must validate the Admin grant and forward the Admin subject and capability headers; the Payments service still requires its internal service key.

Run the integrated checks from the repository root after `docker compose up --build -d --wait`:

```sh
docker compose run --rm --entrypoint node catalog-test payments.mjs
docker compose restart payments
docker compose up -d --wait
docker compose run --rm --entrypoint node catalog-test payments-restart.mjs
```
