ALTER TABLE return_requests
    ADD COLUMN is_synthetic boolean NOT NULL DEFAULT false;

CREATE INDEX return_requests_synthetic_page_idx
    ON return_requests (created_at DESC, id DESC)
    WHERE is_synthetic;

CREATE TABLE fulfillment_admin_audit_events (
    id uuid PRIMARY KEY,
    actor_id varchar(450) NOT NULL,
    actor_type varchar(16) NOT NULL CHECK (actor_type IN ('admin','seller','customer','other')),
    permission varchar(120) NOT NULL CHECK (permission = 'fulfillment.returns.read'),
    action varchar(64) NOT NULL CHECK (action = 'return-request-list-read'),
    target_type varchar(64) NOT NULL CHECK (target_type = 'return-request-list'),
    scope_type varchar(16) NOT NULL CHECK (scope_type = 'global'),
    scope_id varchar(16) NOT NULL CHECK (scope_id = '*'),
    case_reference varchar(64) NOT NULL
        CHECK (case_reference ~ '^[A-Za-z0-9][A-Za-z0-9._-]{1,62}[A-Za-z0-9]$'),
    reason_code varchar(64) NOT NULL
        CHECK (reason_code IN ('synthetic_return_review','invalid_case_context','invalid_reason_code',
            'invalid_pagination','missing_request_marker','denied_role_or_grant')),
    outcome varchar(16) NOT NULL CHECK (outcome IN ('succeeded','denied')),
    correlation_id varchar(128) NOT NULL CHECK (char_length(correlation_id) BETWEEN 1 AND 128),
    result_count integer NOT NULL DEFAULT 0 CHECK (result_count BETWEEN 0 AND 50),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    CHECK ((outcome = 'succeeded' AND reason_code = 'synthetic_return_review') OR
           (outcome = 'denied' AND reason_code <> 'synthetic_return_review')),
    CHECK (outcome <> 'denied' OR result_count = 0)
);

CREATE INDEX fulfillment_admin_return_audit_page_idx
    ON fulfillment_admin_audit_events (created_at DESC, id DESC);
CREATE INDEX fulfillment_admin_return_audit_actor_idx
    ON fulfillment_admin_audit_events (actor_id, created_at DESC, id DESC);
