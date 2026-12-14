CREATE INDEX payment_attempts_reconciliation_page_idx
    ON payment_attempts (updated_at DESC, id DESC)
    WHERE provider='local_simulator' AND status='reconciliation_required';

CREATE TABLE payment_admin_audit_events (
    id uuid PRIMARY KEY,
    actor_id varchar(450) NOT NULL,
    actor_type varchar(16) NOT NULL CHECK (actor_type IN ('admin','seller','customer','anonymous','other')),
    permission varchar(120) NOT NULL CHECK (permission='payments.reconciliation.read'),
    action varchar(64) NOT NULL CHECK (action='payment-exception-list-read'),
    target_type varchar(64) NOT NULL CHECK (target_type='payment-exception-list'),
    scope_type varchar(16) NOT NULL CHECK (scope_type='global'),
    scope_id varchar(16) NOT NULL CHECK (scope_id='*'),
    case_reference varchar(64) NOT NULL,
    reason_code varchar(64) NOT NULL,
    outcome varchar(16) NOT NULL CHECK (outcome IN ('succeeded','denied')),
    correlation_id varchar(128) NOT NULL CHECK (char_length(correlation_id) BETWEEN 1 AND 128),
    result_count integer NOT NULL DEFAULT 0 CHECK (result_count BETWEEN 0 AND 50),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    CONSTRAINT payment_admin_audit_events_case_reference_format_check
        CHECK (case_reference ~ '^[A-Za-z0-9][A-Za-z0-9._-]{1,62}[A-Za-z0-9]$'),
    CONSTRAINT payment_admin_audit_events_reason_code_outcome_check CHECK (
        (outcome='succeeded' AND reason_code='late_capture_review') OR
        (outcome='denied' AND reason_code IN (
            'invalid_case_context','invalid_reason_code','invalid_pagination',
            'missing_request_marker','denied_role_or_grant'
        ))
    )
);
CREATE INDEX payment_admin_audit_events_page_idx
    ON payment_admin_audit_events (created_at DESC, id DESC);
CREATE INDEX payment_admin_audit_events_actor_idx
    ON payment_admin_audit_events (actor_id, created_at DESC, id DESC);
