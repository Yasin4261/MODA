# Security plan

Protect the customer, seller, admin, provider webhook, and service-to-service surfaces as separate trust boundaries. Authenticate internal service calls and authorize each operation in the owning service. Restrict database and message access to the services that need it. Treat the current sample catalog as a development starter.

## User roles

| Role | Access |
| --- | --- |
| Customer | Browse published products and offers, manage their own profile and addresses, and access their own cart, orders, and returns. |
| Seller | Manage offers, prices, and stock for their own boutique. Access that boutique’s seller orders and fulfillment workflows. |
| Admin | Approve sellers, create and publish shared product pages and variants, and perform authorized support operations. Log privileged actions. |

Seller membership scopes access to a boutique. Staff and owner permissions can be assigned within the Seller role. Support permissions can be assigned within the Admin role. Each service verifies the user role and the resource scope when authorizing an operation.

| Risk | Planned controls and acceptance checks |
| --- | --- |
| Account takeover | Use ASP.NET Core Identity with secure, HTTP-only session cookies, anti-forgery protection for state-changing browser requests, login throttling and single-use recovery tokens. Require TOTP MFA for Seller and Admin sessions, issue ten single-use recovery codes after enrollment or factor replacement, and consume each TOTP time step once. Verify recovery and session revocation. |
| Cross-seller or cross-customer access | Enforce resource ownership server-side for every read and mutation. Verify that another seller cannot access offers, orders, exports, uploads, or returns by changing an identifier. Verify customer isolation on addresses and orders. |
| Privileged misuse | Assign seller staff, seller owner, and admin support permissions through scoped grants. Enforce admin-only product and variant publishing while boutiques manage their own offers. Record privileged actions with actor, target, action, reason, outcome and correlation ID. Owning services also retain authorized conflict, not-found and invalid-reference attempts after rolling back the business change. Review access to high-impact refunds and seller payouts. |
| Payment manipulation | Use the provider-hosted checkout or provider-managed payment fields. Compute totals server-side, verify webhook signatures, reconcile amount and currency, and deduplicate events. Verify that retries and out-of-order events cannot duplicate capture, refunds or stock changes. |
| Unsafe uploads and untrusted content | Restrict media type, size and access. Validate file contents before publishing. Serve uploads from a separate media origin and keep text descriptions safely rendered. |
| Secret or customer data exposure | Use TLS, environment-scoped secrets, least-privilege database roles, and encryption for stored data and backups. Redact credentials, tokens, payment data and addresses from logs. Keep production customer data out of development fixtures. |
| Operational and dependency risk | Apply rate limits to abuse-prone endpoints. Scan dependencies and images in CI. Monitor authentication anomalies, provider failures and privileged activity. Document incident contacts, secret rotation and restore procedures. |

Review privacy, retention, invoicing, and marketplace obligations for the selected launch region with qualified local advisers before production. Track unresolved controls and their owners in release planning. Require passing authorization and payment replay tests before enabling the corresponding workflows.

See [Admin features](admin.md) for Admin workflows, route proposals, and release priorities.

Seller and Admin password checks do not create privileged sessions. A new account must enroll a TOTP authenticator and confirm a code first. Subsequent sign-ins require a valid TOTP code or unused recovery code. Factor replacement requires a current TOTP or recovery code, creates a new factor version, replaces recovery codes, and revokes all existing sessions and pending MFA challenges. Password reset revokes sessions and outstanding MFA challenges; it does not bypass MFA.

Lost-factor recovery uses the dedicated `identity.mfa.recover` capability on the exact target `account` scope. The operator cannot reset their own account. Before starting the workflow, Support must verify identity using an independent pre-existing source: an in-person ID review, callback to a phone number already on file, or matching non-secret account/business records established before the incident. Record only the support case, reason, method, and opaque evidence reference. Do not upload or persist identity documents, new contact details, passwords, or the email code. The target must also present the short-lived one-time code delivered to their confirmed account email; this is an additional control, not identity proof by itself. The code expires after ten minutes and allows at most five attempts.

On completion, Identity removes the authenticator and all recovery codes, consumes pending MFA challenges, revokes all active sessions, invalidates the Identity security stamp, and requires fresh authenticator enrollment at the next Admin or Seller sign-in. Identity notifies the account owner and records actor, target, action, outcome, reason, case, evidence method/reference, and correlation ID. If the manual verification step is absent, support must not request or complete a reset. The allowed manual verification methods and evidence retention period are a proposed policy and require marketplace-owner approval before production use; see the [open decisions](decisions.md). Keep the Identity Data Protection key ring stable across restarts and replicas. Staging bootstrap Admin enrollment is required before privileged Admin access is issued.

Identity enables support-assisted recovery by default only in Development. Staging and Production fail closed with `503` unless `Mfa__SupportRecoveryEnabled=true` is explicitly set after the marketplace owner approves the verification and evidence-retention policy.

Before enabling managed accounts, define suspension and grant rules. Proposed behavior hides a suspended boutique’s offers from public browsing, rejects new offers and purchases, and retains scoped support for existing paid orders. Recheck membership on writes made with existing sessions. Prohibit self-granted Admin permissions and test who may grant refund authority.

Identity's Admin customer endpoints use `identity.customers.read` for global, case-relevant search or an exact `account` scope for details; search results mask email and phone. Every lookup requires a support case reference and reason and records a hashed query reference rather than the raw query. `identity.customers.status` allows only active/suspended transitions with a case reference and reason, rejects self-targets and privileged accounts, and revokes the target's sessions/security stamp. Grant managers may assign only the finite global or account scopes exposed in the Admin interface.
