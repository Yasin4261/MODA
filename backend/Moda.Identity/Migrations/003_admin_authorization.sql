CREATE TABLE admin_grants (
    "Id" uuid NOT NULL PRIMARY KEY,
    "UserId" varchar(450) NOT NULL REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE,
    "Capability" varchar(96) NOT NULL CHECK ("Capability" IN (
        'identity.sellers.read',
        'identity.sellers.decide',
        'identity.sellers.status',
        'identity.grants.manage',
        'identity.audit.read',
        'catalog.products.read',
        'catalog.products.create',
        'catalog.products.edit',
        'catalog.products.publish',
        'catalog.audit.read',
        'identity.mfa.recover'
    )),
    "ScopeType" varchar(16) NOT NULL CHECK ("ScopeType" IN ('global', 'seller', 'product', 'account')),
    "ScopeId" varchar(450) NOT NULL,
    "GrantedByUserId" varchar(450) REFERENCES "AspNetUsers" ("Id") ON DELETE SET NULL,
    "Reason" varchar(500),
    "GrantedAt" timestamp with time zone NOT NULL,
    "RevokedAt" timestamp with time zone,
    "RevokedByUserId" varchar(450) REFERENCES "AspNetUsers" ("Id") ON DELETE SET NULL,
    "RevocationReason" varchar(500),
    CHECK (("ScopeType" = 'global' AND "ScopeId" = '*') OR
        ("ScopeType" <> 'global' AND "ScopeId" <> '*' AND length(btrim("ScopeId")) > 0))
);
CREATE INDEX "IX_admin_grants_UserId_RevokedAt" ON admin_grants ("UserId", "RevokedAt");
CREATE INDEX "IX_admin_grants_Capability_Scope_RevokedAt"
    ON admin_grants ("Capability", "ScopeType", "ScopeId", "RevokedAt");
CREATE UNIQUE INDEX "UX_admin_grants_Active"
    ON admin_grants ("UserId", "Capability", "ScopeType", "ScopeId")
    WHERE "RevokedAt" IS NULL;

CREATE TABLE admin_audit_events (
    "Id" uuid NOT NULL PRIMARY KEY,
    "ActorUserId" varchar(450),
    "Permission" varchar(96) NOT NULL,
    "Action" varchar(64) NOT NULL,
    "TargetType" varchar(32) NOT NULL,
    "TargetId" varchar(450) NOT NULL,
    "ScopeType" varchar(16) NOT NULL CHECK ("ScopeType" IN ('global', 'seller', 'product', 'account')),
    "ScopeId" varchar(450) NOT NULL,
    "Reason" varchar(500),
    "Outcome" varchar(16) NOT NULL,
    "CorrelationId" varchar(128) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL
);
CREATE INDEX "IX_admin_audit_events_CreatedAt_Id" ON admin_audit_events ("CreatedAt", "Id");
CREATE INDEX "IX_admin_audit_events_ActorUserId_CreatedAt" ON admin_audit_events ("ActorUserId", "CreatedAt");
CREATE INDEX "IX_admin_audit_events_Target_CreatedAt"
    ON admin_audit_events ("TargetType", "TargetId", "CreatedAt");
CREATE INDEX "IX_admin_audit_events_Outcome_CreatedAt" ON admin_audit_events ("Outcome", "CreatedAt");
CREATE INDEX "IX_admin_audit_events_CorrelationId" ON admin_audit_events ("CorrelationId");

CREATE TABLE admin_bootstrap_markers (
    "PrincipalUserId" varchar(450) NOT NULL PRIMARY KEY REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE,
    "CapabilityVersion" varchar(32) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL
);

INSERT INTO admin_audit_events (
    "Id", "ActorUserId", "Permission", "Action", "TargetType", "TargetId",
    "ScopeType", "ScopeId", "Reason", "Outcome", "CorrelationId", "CreatedAt"
)
SELECT
    "Id", "ActorUserId", 'legacy', "Action", 'seller', "SellerId",
    'seller', "SellerId", "Reason", 'succeeded', 'legacy', "CreatedAt"
FROM seller_audit_events;

ALTER TABLE seller_audit_events
    ADD COLUMN "Permission" varchar(96),
    ADD COLUMN "TargetType" varchar(32),
    ADD COLUMN "TargetId" varchar(450),
    ADD COLUMN "ScopeType" varchar(16),
    ADD COLUMN "ScopeId" varchar(450),
    ADD COLUMN "Outcome" varchar(16),
    ADD COLUMN "CorrelationId" varchar(128);

UPDATE seller_audit_events
SET
    "Permission" = CASE
        WHEN "Action" IN ('application-approved', 'application-rejected') THEN 'identity.sellers.decide'
        WHEN "Action" IN ('seller-suspended', 'seller-reactivated') THEN 'identity.sellers.status'
        ELSE 'identity.sellers.read'
    END,
    "TargetType" = 'seller',
    "TargetId" = "SellerId",
    "ScopeType" = 'seller',
    "ScopeId" = "SellerId",
    "Outcome" = 'succeeded',
    "CorrelationId" = 'legacy-seller-audit-' || "Id"::text
WHERE "Permission" IS NULL;
