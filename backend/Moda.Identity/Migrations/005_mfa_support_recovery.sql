CREATE TABLE mfa_recovery_requests (
    "Id" uuid NOT NULL PRIMARY KEY,
    "TargetUserId" varchar(450) NOT NULL REFERENCES "AspNetUsers" ("Id") ON DELETE RESTRICT,
    "RequestedByAdminUserId" varchar(450) NOT NULL REFERENCES "AspNetUsers" ("Id") ON DELETE RESTRICT,
    "CaseReference" varchar(64) NOT NULL,
    "Reason" varchar(200) NOT NULL,
    "VerificationMethod" varchar(32) NOT NULL CHECK ("VerificationMethod" IN (
        'in_person_id_review', 'on_file_phone_callback', 'existing_account_records'
    )),
    "VerificationReference" varchar(96) NOT NULL,
    "EmailChallengeHash" varchar(64) NOT NULL UNIQUE,
    "CreatedAt" timestamp with time zone NOT NULL,
    "ExpiresAt" timestamp with time zone NOT NULL,
    "Attempts" integer NOT NULL DEFAULT 0 CHECK ("Attempts" >= 0 AND "Attempts" <= 5),
    "ConsumedAt" timestamp with time zone,
    CHECK ("ExpiresAt" > "CreatedAt")
);

CREATE UNIQUE INDEX "UX_mfa_recovery_requests_ActiveTarget"
    ON mfa_recovery_requests ("TargetUserId") WHERE "ConsumedAt" IS NULL;
CREATE INDEX "IX_mfa_recovery_requests_TargetUserId_ConsumedAt"
    ON mfa_recovery_requests ("TargetUserId", "ConsumedAt");
CREATE INDEX "IX_mfa_recovery_requests_ExpiresAt"
    ON mfa_recovery_requests ("ExpiresAt");
