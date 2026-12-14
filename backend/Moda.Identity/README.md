# MODA Identity and Sellers

This service owns managed customer and boutique accounts, seller applications and memberships, approval decisions, seller visibility, and server-revocable sessions. Its PostgreSQL database and numbered SQL migrations belong only to this service. Other services keep seller IDs as references and call the internal routes below; they do not join this database.

## Local setup

Build from the repository root:

```sh
docker build -f backend/Moda.Identity/Dockerfile -t moda-identity .
```

The host requires .NET 10 and PostgreSQL. Set `ConnectionStrings__Store` to the Identity database, then run the image. In the repository Compose setup, use a separate logical database and service credential. `GET /health` is the only route that does not require the service credential.

Development seeds these email-confirmed accounts and approved boutiques. Seeded seller IDs remain stable because existing inventory offers refer to them.

| Alias | Development password | Role | Seller ID |
| --- | --- | --- | --- |
| `admin` | `admin-local` | Admin | — |
| `deniz` | `deniz-local` | Seller | `deniz` |
| `kiyi` | `kiyi-local` | Seller | `kiyi` |
| `adim` | `adim-local` | Seller | `adim` |

Override passwords with `DemoPasswords__admin`, `DemoPasswords__deniz`, `DemoPasswords__kiyi`, and `DemoPasswords__adim`. These fixtures and the legacy `POST /api/v1/session` alias login exist only in Development. The managed `/api/v1/auth/login` endpoint accepts an email or username and uses ASP.NET Core Identity password hashing, lockout, and email confirmation.

All requests except `/health` must include `X-Service-Key`. Browser mutations also need `X-Moda-Request: 1`; the same-origin Catalog edge forwards the request and adds the service key. Catalog should overwrite `X-Moda-Client-IP` with the trusted client address received from Nginx. Identity rate limits authentication endpoints by that header, falling back to the direct remote address.

## Local email and staging setup

In Development, the default email provider is `Console`; generated verification and recovery links are written to service logs. Set `Email__PublicBaseUrl=http://localhost:5173` so those links reach the storefront.

For Mailpit, configure:

```text
Email__Provider=Smtp
Email__PublicBaseUrl=http://localhost:5173
Email__FromAddress=accounts@moda.local
Email__FromName=MODA
Email__Smtp__Host=mailpit
Email__Smtp__Port=1025
Email__Smtp__UseSsl=false
Email__Smtp__Username=
Email__Smtp__Password=
```

For staging, set `Email__Provider=Smtp`, an HTTPS `Email__PublicBaseUrl`, and credentials for the selected SMTP relay. Keep SMTP credentials, the PostgreSQL password, `ServiceKey`, and `BootstrapAdmin__Password` in the staging secret store. Do not enable `Console` delivery outside Development.

## Seller and Admin MFA

Seller and Admin password logins require TOTP MFA. The first login returns `428` with a short-lived `moda.mfa` challenge cookie; request `POST /api/v1/auth/mfa/enrollment` to get the secret and `otpauth` URI, then confirm with `PUT` to the same route and a six-digit code. Identity creates the privileged session only after confirmation and returns ten single-use recovery codes once. Later password logins return `202` and require `POST /api/v1/auth/mfa/challenge` with a TOTP or unused recovery code.

The authenticated `POST /api/v1/auth/mfa/change` route accepts the current TOTP or a recovery code, then starts a new enrollment. Confirming the replacement factor invalidates every existing session and pending MFA challenge, increments the factor version, replaces recovery codes, and signs in the current browser with the new factor. Password reset revokes sessions and pending MFA challenges. Logout revokes the current session and any challenge cookie present in that browser. If an account loses both its authenticator and every recovery code, use the audited support-recovery process tracked in [issue #10](https://github.com/Yasin4261/MODA/issues/10); do not reset MFA through the password-reset link.

Persist the Identity Data Protection key ring across deploys and replicas using `DataProtection__KeyPath` and a shared `DataProtection__ApplicationName`; the Compose stack mounts a persistent key volume. The bootstrap Admin must complete MFA enrollment on the first staging sign-in before Admin endpoints become available. Remove the bootstrap password after enrollment and access confirmation. `Mfa__DevelopmentSecret` is an optional Development-only fixture setting for the seeded demo accounts; it must never be configured in staging or production. The Compose integration tests use a known development-only seed through `MODA_DEVELOPMENT_MFA_SECRET` and `MODA_TEST_MFA_SECRET`.

Provision the first staging administrator through environment configuration:

```text
BootstrapAdmin__Email=admin@example.com
BootstrapAdmin__Password=<secret>
BootstrapAdmin__DisplayName=MODA Administrator
BootstrapAdmin__UserName=admin@example.com
```

When no account with that email exists, startup creates an email-confirmed `Admin` account. Later startups do not reset its password. Remove or rotate the bootstrap secret after provisioning. No public registration route can grant Admin.

To provision initial global Admin grants for additional accounts, configure `AdminGrants__BootstrapEmails` with a comma-, semicolon-, or newline-separated list of email addresses. In Compose, use `MODA_BOOTSTRAP_ADMIN_GRANT_EMAILS`. Every listed address must already belong to an `Admin` account; startup fails if an account is missing or has another role. Provisioning runs once per account and records its grants and audit events, so adding an email to this list later does not expand an account that has already been bootstrapped.

Persist cookie encryption keys across container recreation. Set `DataProtection__KeyPath=/app/keys` and mount a private persistent volume at that path. Keep `DataProtection__ApplicationName=MODA.Identity` consistent across replicas. Set `Session__SecureCookie=true` in staging/production; local HTTP development defaults it to false. Configure `Session__CookieName=moda.session` and `Session__LifetimeMinutes=120` consistently with the edge.

## Public edge routes

The service is internal to the public Catalog edge. The Catalog proxy must preserve request cookies for the public session routes, add `X-Service-Key` to all forwarded requests, and remove any client-supplied `X-Moda-Client-IP` before setting it from its trusted edge address.

| Route | Input | Result |
| --- | --- | --- |
| `POST /api/v1/auth/customers/register` | `{ "email", "password", "displayName" }` | `201 { id, email, verificationRequired: true }` |
| `POST /api/v1/auth/sellers/register` | `{ "email", "password", "displayName", "boutiqueName", "slug", "description?", "contactPhone?", "city?" }` | `201 { applicationId, sellerId, status: "Pending", verificationRequired: true }` |
| `POST /api/v1/auth/login` | `{ "email", "password" }` | Customers return `200` plus `moda.session`; Seller/Admin return `428` before enrollment or `202` for an MFA challenge |
| `POST /api/v1/auth/mfa/enrollment` | Challenge cookie | `200` with enrollment secret and `otpauth` URI |
| `PUT /api/v1/auth/mfa/enrollment` | `{ "code" }` plus challenge cookie | `200 { session, recoveryCodes }`; enables or replaces MFA |
| `POST /api/v1/auth/mfa/challenge` | `{ "code" }` or `{ "recoveryCode" }` plus challenge cookie | `200` session and `moda.session`; consumes the proof once |
| `POST /api/v1/auth/mfa/change` | `{ "code" }` or `{ "recoveryCode" }` plus authenticated session | `200 { enrollmentRequired: true }`; starts factor replacement |
| `POST /api/v1/auth/logout` | — | `204`, revokes the current session |
| `GET /api/v1/auth/session` | — | Current session or the anonymous visitor shape |
| `GET/POST/DELETE /api/v1/session` | Compatibility session API; development POST takes `{ "account", "password" }` | Preserves the current storefront contract |
| `POST /api/v1/auth/email/verify` | `{ "userId", "token" }` | `204` or `400` |
| `POST /api/v1/auth/email/resend` | `{ "email" }` | Generic `202` response |
| `POST /api/v1/auth/password/forgot` | `{ "email" }` | Generic `202` response |
| `POST /api/v1/auth/password/reset` | `{ "userId", "token", "newPassword" }` | `204` or `400`; revokes all user sessions |
| `GET /api/v1/sellers` | — | `{ items: [{ id, slug, name, description, city }] }`, approved boutiques only |
| `GET /api/v1/sellers/{slug}` | — | Public boutique or `404` if unapproved/suspended/missing |
| `GET /api/v1/admin/seller-applications` | Optional `?status=Pending\|Approved\|Rejected\|Suspended` | Admin-only `{ items: [...] }`; `status` is the seller lifecycle status and `applicationStatus` preserves the application decision; without a filter includes every row |
| `POST /api/v1/admin/seller-applications/{id}/decisions` | `{ "decision": "approve"|"reject", "reason": "..." }` | Admin-only `204`; `409` if no longer pending |
| `POST /api/v1/admin/sellers/{sellerId}/suspension` | `{ "reason": "..." }` | Admin-only `204`; `409` if seller is not approved |
| `POST /api/v1/admin/sellers/{sellerId}/reactivation` | `{ "reason": "..." }` | Admin-only `204`; `409` if seller is not suspended |

Invalid fields/tokens return `400`, duplicate email/slug returns `409`, invalid credentials and unconfirmed email return `401`, wrong role returns `403`, and throttled auth calls return `429`. Password recovery and email resend have the same `202` response whether or not the account exists.

For verification, the email links are `/verify-email?userId=...&token=...` and `/reset-password?userId=...&token=...` under `Email__PublicBaseUrl`. The frontend posts their query values to the verification or reset routes above.

An active seller session returns `role: "Seller"`, `id` and `sellerId` equal to the boutique ID, `subjectId` equal to the Identity user ID, and `name` equal to the boutique name. A verified pending applicant receives a valid low-privilege session with `role: "SellerApplicant"` and `sellerStatus: "Pending"`; seller-authorized routes must reject it. Cookie principals keep the Identity user ID in `NameIdentifier` and carry a separate `seller_id` claim.

## Internal contracts

Every internal route requires `X-Service-Key`; callers should compare the service credential in constant time.

| Route | Input | Result |
| --- | --- | --- |
| `POST /internal/sessions/validate` | Forward the `moda.session` cookie and service key | `200 { id, subjectId, name, role, sellerId, sellerStatus }` for an active session; `401` if absent, expired, revoked, or suspended |
| `POST /internal/sellers/active` | `{ "ids": ["deniz", "kiyi"] }` | `{ "ids": [only approved, non-suspended seller IDs] }` |

The batch seller route accepts at most 500 IDs. Call it once for the distinct seller IDs in a browse response, and omit the call when there are no offers.

## Seller lifecycle and session revocation

Registration creates a pending seller, a pending owner membership, and an application. A verified applicant can log in, but receives `SellerApplicant`, never `Seller`, until an Admin approves the application. Approval activates the membership and grants Seller. Approval, rejection, suspension, and reactivation require an audit reason. Duplicate decisions return `409`.

Suspension hides the boutique from public lists and the internal active-seller filter, blocks new seller sessions, and revokes every existing session for that boutique. Existing cookies fail the next Identity validation. Re-activation restores the boutique and membership; staff must sign in again to receive a new session. Logout and password reset also revoke session tickets. Each decision and status change writes an audit event with actor, permission, action, target, reason, outcome, correlation ID, and time.

## Support-assisted MFA recovery

The scoped recovery workflow is enabled by default only in Development. Staging and Production return `503` for both recovery endpoints unless `Mfa__SupportRecoveryEnabled=true` is explicitly configured. In Compose, set `MODA_SUPPORT_MFA_RECOVERY_ENABLED=true`. Enable it only after the marketplace owner approves the independent identity-check methods and evidence-retention policy in `docs/ai/decisions.md`; an Admin attestation is not a substitute for that approval.

Cross-service smoke tests for registration, email verification, recovery, MFA enrollment and replay prevention, role boundaries, boutique visibility, suspension, and session revocation live in `tests/catalog/identity.mjs` and are run through the repository Docker workflow.
