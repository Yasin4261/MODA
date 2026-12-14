CREATE TABLE fulfillment_admin_audit_search_events (
    id uuid PRIMARY KEY,
    actor_id varchar(450) NOT NULL,
    actor_type varchar(16) NOT NULL CHECK (actor_type IN ('admin','seller','customer','other')),
    permission varchar(120) NOT NULL CHECK (permission = 'fulfillment.audit.read'),
    action varchar(64) NOT NULL CHECK (action = 'audit-search'),
    target_type varchar(64) NOT NULL CHECK (target_type = 'audit-search'),
    scope_type varchar(16) NOT NULL CHECK (scope_type = 'global'),
    scope_id varchar(16) NOT NULL CHECK (scope_id = '*'),
    case_reference varchar(64) NOT NULL
        CHECK (case_reference ~ '^[A-Za-z0-9][A-Za-z0-9._-]{1,62}[A-Za-z0-9]$'),
    reason_code varchar(64) NOT NULL CHECK (reason_code IN (
        'admin_audit_search_review','invalid_case_context','invalid_reason_code',
        'missing_request_marker','denied_role_or_grant','invalid_cursor',
        'invalid_date_range','invalid_pagination','invalid_query')),
    outcome varchar(16) NOT NULL CHECK (outcome IN ('succeeded','denied')),
    correlation_id varchar(128) NOT NULL CHECK (char_length(correlation_id) BETWEEN 1 AND 128),
    filter_hash char(64) NOT NULL,
    result_count integer NOT NULL CHECK (result_count BETWEEN 0 AND 100),
    page_size integer NOT NULL CHECK (page_size BETWEEN 0 AND 100),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    CHECK ((outcome = 'succeeded' AND reason_code = 'admin_audit_search_review' AND page_size BETWEEN 1 AND 100) OR
           (outcome = 'denied' AND reason_code <> 'admin_audit_search_review' AND result_count = 0))
);

CREATE INDEX fulfillment_admin_audit_search_page_idx
    ON fulfillment_admin_audit_search_events (created_at DESC, id DESC);
CREATE INDEX fulfillment_admin_audit_search_actor_idx
    ON fulfillment_admin_audit_search_events (actor_id, created_at DESC, id DESC);
CREATE INDEX fulfillment_audit_events_page_idx
    ON fulfillment_audit_events (created_at DESC, id DESC);
CREATE INDEX fulfillment_audit_events_actor_idx
    ON fulfillment_audit_events (actor_id, created_at DESC, id DESC);
CREATE INDEX fulfillment_admin_order_timeline_audit_page_idx
    ON fulfillment_admin_order_timeline_audit_events (created_at DESC, id DESC);

CREATE FUNCTION protect_fulfillment_admin_audit_search_events()
RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'Fulfillment Admin audit-search events are append-only'
        USING ERRCODE = '23514';
END;
$$;
CREATE TRIGGER fulfillment_admin_audit_search_events_immutable
    BEFORE UPDATE OR DELETE ON fulfillment_admin_audit_search_events
    FOR EACH ROW EXECUTE FUNCTION protect_fulfillment_admin_audit_search_events();
