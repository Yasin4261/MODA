ALTER TABLE admin_grants
    DROP CONSTRAINT IF EXISTS "admin_grants_Capability_check";

ALTER TABLE admin_grants
    DROP CONSTRAINT IF EXISTS admin_grants_capability_allowed;

ALTER TABLE admin_grants
    ADD CONSTRAINT admin_grants_capability_allowed CHECK ("Capability" IN (
        'identity.sellers.read',
        'identity.sellers.decide',
        'identity.sellers.status',
        'identity.customers.read',
        'identity.customers.status',
        'identity.grants.manage',
        'identity.audit.read',
        'catalog.products.read',
        'catalog.products.create',
        'catalog.products.edit',
        'catalog.products.publish',
        'catalog.audit.read',
        'identity.mfa.recover',
        'payments.settlements.simulate',
        'payments.reconciliation.read',
        'fulfillment.returns.read'
    ));

ALTER TABLE admin_grants
    ADD CONSTRAINT admin_grants_fulfillment_returns_global CHECK (
        "Capability" <> 'fulfillment.returns.read' OR
        ("ScopeType" = 'global' AND "ScopeId" = '*')
    );

WITH new_grants AS (
    INSERT INTO admin_grants (
        "Id", "UserId", "Capability", "ScopeType", "ScopeId", "GrantedByUserId",
        "Reason", "GrantedAt", "RevokedAt", "RevokedByUserId", "RevocationReason"
    )
    SELECT gen_random_uuid(), marker."PrincipalUserId", 'fulfillment.returns.read', 'global', '*', NULL,
           'Environment-provisioned initial Admin authority.', clock_timestamp(), NULL, NULL, NULL
    FROM admin_bootstrap_markers marker
    WHERE NOT EXISTS (
        SELECT 1 FROM admin_grants grant_row
        WHERE grant_row."UserId" = marker."PrincipalUserId"
          AND grant_row."Capability" = 'fulfillment.returns.read'
          AND grant_row."ScopeType" = 'global'
          AND grant_row."ScopeId" = '*'
          AND grant_row."RevokedAt" IS NULL
    )
    RETURNING "UserId"
)
INSERT INTO admin_audit_events (
    "Id", "ActorUserId", "Permission", "Action", "TargetType", "TargetId",
    "ScopeType", "ScopeId", "Reason", "Outcome", "CorrelationId", "CreatedAt"
)
SELECT gen_random_uuid(), NULL, 'fulfillment.returns.read', 'bootstrap-grant', 'account', new_grant."UserId",
       'global', '*', 'Environment-provisioned initial Admin authority.', 'succeeded',
       'migration-011-bootstrap-grant-' || md5(new_grant."UserId"), clock_timestamp()
FROM new_grants new_grant;
