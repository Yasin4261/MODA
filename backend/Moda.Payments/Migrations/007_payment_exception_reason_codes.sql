-- PaymentsMigrations.Apply runs pending migrations in filename order in one transaction.
DO $$
DECLARE
    has_reason boolean;
    has_reason_code boolean;
BEGIN
    SELECT EXISTS (
        SELECT 1 FROM information_schema.columns
        WHERE table_schema=current_schema() AND table_name='payment_admin_audit_events' AND column_name='reason'
    ) INTO has_reason;
    SELECT EXISTS (
        SELECT 1 FROM information_schema.columns
        WHERE table_schema=current_schema() AND table_name='payment_admin_audit_events' AND column_name='reason_code'
    ) INTO has_reason_code;

    IF has_reason AND NOT has_reason_code THEN
        ALTER TABLE payment_admin_audit_events RENAME COLUMN reason TO reason_code;
    ELSIF has_reason AND has_reason_code THEN
        ALTER TABLE payment_admin_audit_events DROP COLUMN reason;
    ELSIF NOT has_reason_code THEN
        RAISE EXCEPTION 'payment_admin_audit_events has neither reason nor reason_code';
    END IF;
END $$;

-- Migration 006 only bounded the length, so even a syntactically valid reference
-- could contain personal or payment data. Historical references are not safe to
-- retain; replace all of them with one opaque marker before installing the format check.
UPDATE payment_admin_audit_events
SET case_reference='legacy-case';

UPDATE payment_admin_audit_events
SET reason_code=CASE WHEN outcome='succeeded' THEN 'late_capture_review' ELSE 'invalid_reason_code' END;

ALTER TABLE payment_admin_audit_events
    ALTER COLUMN case_reference SET NOT NULL,
    ALTER COLUMN reason_code TYPE varchar(64),
    ALTER COLUMN reason_code SET NOT NULL;

ALTER TABLE payment_admin_audit_events
    DROP CONSTRAINT IF EXISTS payment_admin_audit_events_reason_check,
    DROP CONSTRAINT IF EXISTS payment_admin_audit_events_reason_code_check,
    DROP CONSTRAINT IF EXISTS payment_admin_audit_events_reason_code_outcome_check,
    DROP CONSTRAINT IF EXISTS payment_admin_audit_events_case_reference_check,
    DROP CONSTRAINT IF EXISTS payment_admin_audit_events_case_reference_format_check;

ALTER TABLE payment_admin_audit_events
    ADD CONSTRAINT payment_admin_audit_events_case_reference_format_check
        CHECK (case_reference ~ '^[A-Za-z0-9][A-Za-z0-9._-]{1,62}[A-Za-z0-9]$'),
    ADD CONSTRAINT payment_admin_audit_events_reason_code_outcome_check CHECK (
        (outcome='succeeded' AND reason_code='late_capture_review') OR
        (outcome='denied' AND reason_code IN (
            'invalid_case_context','invalid_reason_code','invalid_pagination',
            'missing_request_marker','denied_role_or_grant'
        ))
    );
