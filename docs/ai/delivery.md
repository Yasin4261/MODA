# Delivery and verification

| Stage | Evidence |
| --- | --- |
| Feature brief | Actor, workflow, acceptance examples, data changes, permissions, and ownership of open decisions. |
| Pull request | Build the API and frontend, validate Compose configuration, and run tests for changed business rules. Keep sensitive fixtures synthetic. |
| Integration | Build each changed service and run its domain and adapter tests. Use PostgreSQL for migration, stock contention and idempotency checks. Test API and event contracts, duplicate messages and recovery after a service restart. Use provider test environments for payment and shipping. |
| Staging | Exercise browse, seller offer management, multi-seller checkout, failed payment recovery, shipment, return and refund as those features become available. Test role boundaries and mobile accessibility. |
| Production readiness | Verify deployment and data recovery, alerts, operational ownership, provider credentials and reconciliation, and launch-specific privacy and support processes. |

Deploy an immutable build through staging into production. Apply versioned migrations as a controlled release step. Run smoke checks after deployment and retain the previous compatible application image. If a migration changes data irreversibly, validate recovery and document the recovery decision before release.

Monitor API failures and latency, checkout conversion, stock reservation expiry, failed webhook delivery, payment reconciliation discrepancies, and worker backlog. Assign owners for incident response and seller and customer support. Set recovery and capacity targets after launch scope and expected volume are confirmed.
