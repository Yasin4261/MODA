-- Replace payment-number-like case references in Identity-owned structured and audit data.
UPDATE mfa_recovery_requests
SET "CaseReference"='missing-case'
WHERE "CaseReference" ~ '[0-9]([._-]?[0-9]){11}';

-- Customer-admin audit context is stored as `case:<reference>; <reason>`.
UPDATE admin_audit_events
SET "Reason"=regexp_replace("Reason", '^case:[^;]*;', 'case:missing-case;')
WHERE "Reason" ~ '^case:[^;]*[0-9]([._-]?[0-9]){11}[^;]*;';

-- MFA recovery audit context embeds only the case-reference prefix before the first semicolon.
-- Preserve the independent evidence reference and operator reason fields unchanged.
UPDATE admin_audit_events
SET "Reason"=regexp_replace("Reason", '^case=[^;]*;', 'case=missing-case;')
WHERE "Reason" ~ '^case=[^;]*[0-9]([._-]?[0-9]){11}[^;]*;';

UPDATE mfa_audit_events
SET "Reason"=regexp_replace("Reason", '^case=[^;]*;', 'case=missing-case;')
WHERE "Reason" ~ '^case=[^;]*[0-9]([._-]?[0-9]){11}[^;]*;';

-- Completion-denied rows can contain the caller's case reference as the whole reason.
UPDATE admin_audit_events
SET "Reason"='missing-case'
WHERE "Action"='mfa-recovery-completion-denied'
  AND "Reason" ~ '[0-9]([._-]?[0-9]){11}';

-- These notification actions store the case reference as the whole audit reason.
UPDATE admin_audit_events
SET "Reason"='missing-case'
WHERE "Action" IN ('mfa-recovery-owner-notified','mfa-recovery-owner-notification-failed')
  AND "Reason" ~ '[0-9]([._-]?[0-9]){11}';

ALTER TABLE mfa_recovery_requests
    ADD CONSTRAINT mfa_recovery_requests_case_reference_safe
        CHECK (
            "CaseReference" ~ '^[A-Za-z0-9][A-Za-z0-9._:/-]{0,63}$'
            AND "CaseReference" !~ '[0-9]([._-]?[0-9]){11}'
        );
