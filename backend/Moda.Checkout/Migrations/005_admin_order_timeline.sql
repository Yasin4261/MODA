CREATE TABLE checkout_order_status_events (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    order_id uuid NOT NULL REFERENCES checkout_orders(id) ON DELETE RESTRICT,
    previous_status text NULL,
    status text NOT NULL,
    occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    is_baseline boolean NOT NULL DEFAULT false,
    CHECK (status IN ('reservation_pending', 'awaiting_payment', 'reservation_failed', 'expired', 'confirmed')),
    CHECK (previous_status IS NULL OR previous_status IN
        ('reservation_pending', 'awaiting_payment', 'reservation_failed', 'expired', 'confirmed'))
);
CREATE INDEX checkout_order_status_events_order_idx
    ON checkout_order_status_events(order_id, occurred_at, id);

-- Migration-time snapshots preserve current status for older synthetic orders
-- without inventing transitions that were not recorded by the earlier schema.
INSERT INTO checkout_order_status_events(order_id, previous_status, status, occurred_at, is_baseline)
SELECT id, NULL, status, clock_timestamp(), true
FROM checkout_orders
WHERE is_synthetic=true;

CREATE FUNCTION append_checkout_order_status_event()
RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'INSERT' THEN
        INSERT INTO checkout_order_status_events(order_id, previous_status, status)
        VALUES (NEW.id, NULL, NEW.status);
    ELSIF NEW.status IS DISTINCT FROM OLD.status THEN
        INSERT INTO checkout_order_status_events(order_id, previous_status, status)
        VALUES (NEW.id, OLD.status, NEW.status);
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER checkout_order_status_event_insert
    AFTER INSERT ON checkout_orders
    FOR EACH ROW EXECUTE FUNCTION append_checkout_order_status_event();
CREATE TRIGGER checkout_order_status_event_update
    AFTER UPDATE OF status ON checkout_orders
    FOR EACH ROW WHEN (OLD.status IS DISTINCT FROM NEW.status)
    EXECUTE FUNCTION append_checkout_order_status_event();

CREATE FUNCTION protect_checkout_order_status_event_history()
RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'checkout order status events are append-only'
        USING ERRCODE = '23514';
END;
$$;

CREATE TRIGGER checkout_order_status_events_immutable
    BEFORE UPDATE OR DELETE ON checkout_order_status_events
    FOR EACH ROW EXECUTE FUNCTION protect_checkout_order_status_event_history();

CREATE TABLE checkout_admin_order_timeline_audit_events (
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
        'missing_request_marker','denied_role_or_grant','not_found')),
    outcome varchar(16) NOT NULL CHECK (outcome IN ('succeeded','denied','not-found')),
    correlation_id varchar(128) NOT NULL CHECK (char_length(correlation_id) BETWEEN 1 AND 128),
    result_count integer NOT NULL DEFAULT 0 CHECK (result_count BETWEEN 0 AND 500),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    CHECK ((outcome = 'succeeded' AND reason_code = 'synthetic_order_timeline_review') OR
           (outcome = 'denied' AND reason_code <> 'synthetic_order_timeline_review' AND reason_code <> 'not_found') OR
           (outcome = 'not-found' AND reason_code = 'not_found')),
    CHECK (outcome = 'succeeded' OR result_count = 0)
);
CREATE INDEX checkout_admin_order_timeline_audit_order_idx
    ON checkout_admin_order_timeline_audit_events(target_order_id, created_at DESC);
CREATE INDEX checkout_admin_order_timeline_audit_actor_idx
    ON checkout_admin_order_timeline_audit_events(actor_id, created_at DESC);

CREATE FUNCTION protect_checkout_admin_order_timeline_audit()
RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'Checkout Admin order timeline audits are append-only'
        USING ERRCODE = '23514';
END;
$$;
CREATE TRIGGER checkout_admin_order_timeline_audit_immutable
    BEFORE UPDATE OR DELETE ON checkout_admin_order_timeline_audit_events
    FOR EACH ROW EXECUTE FUNCTION protect_checkout_admin_order_timeline_audit();
