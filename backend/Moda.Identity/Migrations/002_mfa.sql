ALTER TABLE session_tickets
    ADD COLUMN "MfaFactorVersion" integer;

CREATE TABLE mfa_factors (
    "UserId" varchar(450) NOT NULL PRIMARY KEY REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE,
    "ProtectedSecret" text NOT NULL,
    "EnabledAt" timestamp with time zone NOT NULL,
    "LastUsedStep" bigint,
    "Version" integer NOT NULL DEFAULT 1 CHECK ("Version" > 0)
);

CREATE TABLE mfa_recovery_codes (
    "Id" uuid NOT NULL PRIMARY KEY,
    "UserId" varchar(450) NOT NULL REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE,
    "CodeHash" varchar(64) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "ConsumedAt" timestamp with time zone,
    UNIQUE ("UserId", "CodeHash")
);
CREATE INDEX "IX_mfa_recovery_codes_UserId_ConsumedAt" ON mfa_recovery_codes ("UserId", "ConsumedAt");

CREATE TABLE mfa_challenges (
    "Id" uuid NOT NULL PRIMARY KEY,
    "TokenHash" varchar(64) NOT NULL UNIQUE,
    "UserId" varchar(450) NOT NULL REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE,
    "Purpose" varchar(16) NOT NULL CHECK ("Purpose" IN ('Enrollment', 'Login', 'Change')),
    "CreatedAt" timestamp with time zone NOT NULL,
    "ExpiresAt" timestamp with time zone NOT NULL,
    "Attempts" integer NOT NULL DEFAULT 0 CHECK ("Attempts" >= 0),
    "ConsumedAt" timestamp with time zone,
    "PendingSecretProtected" text,
    "FactorVersion" integer,
    CHECK (("Purpose" = 'Change') = ("FactorVersion" IS NOT NULL))
);
CREATE INDEX "IX_mfa_challenges_UserId_ExpiresAt" ON mfa_challenges ("UserId", "ExpiresAt");

CREATE TABLE mfa_audit_events (
    "Id" uuid NOT NULL PRIMARY KEY,
    "ActorUserId" varchar(450) NOT NULL REFERENCES "AspNetUsers" ("Id") ON DELETE RESTRICT,
    "TargetUserId" varchar(450) NOT NULL REFERENCES "AspNetUsers" ("Id") ON DELETE RESTRICT,
    "Action" varchar(32) NOT NULL,
    "Reason" varchar(500),
    "CreatedAt" timestamp with time zone NOT NULL
);
CREATE INDEX "IX_mfa_audit_events_TargetUserId_CreatedAt" ON mfa_audit_events ("TargetUserId", "CreatedAt");
