# Admin features

The Admin workspace supports product publishing, boutique approval, marketplace oversight, and customer support. Each owning microservice authorizes Admin actions through scoped permissions. The routes below extend the [API plan](api.md) under `/api/v1`.

| Workspace | Admin capabilities | Proposed API |
| --- | --- | --- |
| Dashboard | Show active boutiques, unpublished products, orders needing attention, payment discrepancies, return queues, and unassigned chats. Filter by date and boutique. | `GET /admin/dashboard` |
| Catalog and photos | Create and edit shared products, categories, variants, attributes, and photos. Preview and publish products, archive discontinued products, and investigate listing reports. | `GET /admin/products?status=&cursor=`, `POST /admin/products/{id}/publication`, `POST /admin/products/{id}/archival`, `POST /admin/categories` |
| Boutique sellers | Review applications, view authorized seller data, approve or reject applications with a reason, suspend or reinstate a boutique, and review offers and stock exceptions. Sellers manage offer prices and stock. | `GET /admin/sellers`, `GET /admin/sellers/{id}`, `POST /admin/seller-applications/{id}/decisions`, `POST /admin/sellers/{id}/status-transitions`, `GET /admin/offers` |
| Customers | Search case-relevant accounts, resolve account issues, and suspend or restore access where authorized. Lists mask email and phone; sensitive reads and status changes require case references, reasons, scoped grants and audit events. | `GET /admin/customers`, `GET /admin/customers/{id}`, `POST /admin/customers/{id}/status-transitions` |
| Lost MFA recovery | Use the exact account-scoped `identity.mfa.recover` grant. Require a case, reason, support attestation of an approved independent identity check, and the target's short-lived code from their confirmed email. Never allow self-reset or store raw identity documents. | `POST /admin/accounts/{id}/mfa-recovery`, `POST /admin/accounts/{id}/mfa-recovery/{requestId}/complete` |
| Orders and fulfillment | Search customer and seller orders, inspect payment and shipment timelines, investigate delayed shipments and returns, and initiate permitted cancellations or refunds through the owning services. | `GET /admin/orders`, `GET /admin/orders/{id}/timeline`, `POST /admin/orders/{id}/cancellations`, `POST /admin/orders/{id}/refunds` |
| Payments and settlements | Review local-simulator reconciliation exceptions read-only under a separate global grant. Record an opaque case reference and an allowlisted reason code for every page. Real provider discrepancies, refunds, seller ledger and payout operations remain gated by commercial and legal decisions. | `GET /admin/payment-exceptions?limit=&cursor=` (`payments.reconciliation.read`), later `GET /admin/payouts`, `GET /admin/sellers/{id}/ledger` |
| Reviews and support | Moderate reported comments and ratings. Triage, assign and respond to support conversations. Restrict access to case participants and assigned staff. | `GET /admin/review-reports`, `POST /admin/reviews/{id}/moderation-decisions`, `GET /admin/support/conversations` |
| Promotions and rewards | Schedule campaigns, set budget and eligibility, preview discount combinations, monitor redemptions, and review rewards adjustments. | `GET/POST /admin/campaigns`, `GET /admin/campaigns/{id}/redemptions`, `POST /admin/rewards/adjustments` |
| Access and audit | Manage scoped Admin grants and search audit events by actor, action, target, outcome, correlation ID, and date. Supported outcomes are `succeeded`, `denied`, `conflict`, `not-found`, and `invalid-reference`. Require an explicit grant for data exports. | `PUT /admin/accounts/{id}/grants`, `GET /admin/audit-events` |

## Reporting and forecasting

Start with descriptive reports for sales in TRY, order volume, returns, stockouts, campaign usage, and support response times. Define how canceled orders and refunds affect each metric. Build reports from service-owned events or read APIs and label when the data was last refreshed.

Once enough history is available, evaluate forecasts for product or category demand, inventory stockout risk, and support volume. Compare results with a simple historical baseline and show the date range, forecast horizon, uncertainty, and data freshness. Keep forecasts advisory so admins can review the evidence before acting. Forecasting approach and launch timing remain open.

## Release order and verification

1. **Catalog and boutique operations** — Admin sign-in with MFA, product editor and publishing, seller approval, dashboard queues, and audit events.
2. **Order operations and support** — Customer lookup, order timelines, cancellations, refund workflows, review moderation, and chat assignment.
3. **Finance, campaigns and insights** — Reconciliation, payout visibility, campaign and rewards controls, reporting, and evaluated forecasts.

Verify that Customers and Sellers cannot invoke Admin actions. Verify that scoped Admin grants limit access to sensitive records and financial mutations. Capture actor, permission, action, target, reason, outcome and correlation ID for privileged changes. For MFA recovery, verify denied access, self-reset denial, required manual evidence, owner email challenge and notice, factor/session/challenge revocation, fresh enrollment, and audit correlation. Use reversible status transitions where viable, and verify that retries do not duplicate refunds, payouts, or rewards adjustments.

## Launch scope for the remaining Admin domains

The launch candidate should include case-scoped customer lookup and status controls in Identity, seller shipment tracking and customer return requests in Fulfillment/Checkout, plus a read-only queue for local `reconciliation_required` payment attempts. That queue requires global `payments.reconciliation.read`, an opaque case reference, an allowlisted reason code, and Payments-owned access audit; customer and payment data must not appear in case references. It provides no financial or return-decision actions. Real-provider reconciliation, capture/refund/reversal, seller ledger and payout behavior remain gated by issue #18. Search lists expose masked contact fields; a customer detail read requires either a global `identity.customers.read` grant or an exact `account` scope and records the case/reason. Status transitions require `identity.customers.status` with global or exact-account scope, reject self-targets, and revoke current sessions.

Reviews and moderation, support conversations, promotions/rewards, forecasts, and data exports remain outside the first checkout launch until their owning services, finite capabilities, privacy rules and audit routes exist. Track those as separate follow-up work rather than granting speculative Admin permissions. Financial mutations remain in #16 and depend on #18; a local simulator or synthetic shipment cannot authorize live money movement.
