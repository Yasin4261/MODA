CREATE TABLE payments_admin_order_timeline_audit_events (
    id uuid PRIMARY KEY,
    actor_id varchar(450) NOT NULL,
    actor_type varchar(16) NOT NULL CHECK (actor_type IN ('admin','seller','customer','other')),
    permission varchar(120) NOT NULL CHECK (permission = 'orders.timeline.read'),
    action varchar(64) NOT NULL CHECK (action = 'order-timeline-read'),
    target_type varchar(32) NOT NULL CHECK (target_type = 'order'),
    target_order_id uuid NOT NULL,
    scope_type varchar(16) NOT NULL CHECK (scope_type = 'global'),
    scope_id varchar(16) NOT NULL CHECK (scope_id = '*'),
    case_reference varchar(64) NOT NULL
        CHECK (case_reference ~ '^[A-Za-z0-9][A-Za-z0-9._-]{1,62}[A-Za-z0-9]$'),
    reason_code varchar(64) NOT NULL CHECK (reason_code IN (
        'synthetic_order_timeline_review','invalid_case_context','invalid_reason_code',
        'missing_request_marker','denied_role_or_grant')),
    outcome varchar(16) NOT NULL CHECK (outcome IN ('succeeded','denied')),
    correlation_id varchar(128) NOT NULL CHECK (char_length(correlation_id) BETWEEN 1 AND 128),
    result_count integer NOT NULL DEFAULT 0 CHECK (result_count >= 0),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    CHECK ((outcome = 'succeeded' AND reason_code = 'synthetic_order_timeline_review') OR
           (outcome = 'denied' AND reason_code <> 'synthetic_order_timeline_review')),
    CHECK (outcome = 'succeeded' OR result_count = 0)
);

CREATE INDEX payments_admin_order_timeline_audit_order_idx
    ON payments_admin_order_timeline_audit_events(target_order_id, created_at DESC);
CREATE INDEX payments_admin_order_timeline_audit_actor_idx
    ON payments_admin_order_timeline_audit_events(actor_id, created_at DESC);

CREATE FUNCTION protect_payments_admin_order_timeline_audit()
RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'Payments Admin order timeline audits are append-only'
        USING ERRCODE = '23514';
END;
$$;
CREATE TRIGGER payments_admin_order_timeline_audit_immutable
    BEFORE UPDATE OR DELETE ON payments_admin_order_timeline_audit_events
    FOR EACH ROW EXECUTE FUNCTION protect_payments_admin_order_timeline_audit();
