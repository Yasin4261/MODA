CREATE TABLE admin_audit_events (
    id uuid PRIMARY KEY,
    occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    actor_user_id varchar(450) NOT NULL CHECK (length(btrim(actor_user_id)) > 0),
    permission varchar(120) NOT NULL CHECK (length(btrim(permission)) > 0),
    action varchar(120) NOT NULL CHECK (length(btrim(action)) > 0),
    target_type varchar(40) NOT NULL CHECK (length(btrim(target_type)) > 0),
    target_id varchar(450),
    scope_type varchar(40) NOT NULL CHECK (scope_type IN ('global','product')),
    scope_id varchar(450),
    reason varchar(1000),
    outcome varchar(40) NOT NULL CHECK (outcome='succeeded'),
    correlation_id varchar(64) NOT NULL CHECK (length(btrim(correlation_id)) > 0),
    CHECK ((scope_type='global' AND scope_id IS NULL) OR (scope_type='product' AND scope_id IS NOT NULL))
);
CREATE INDEX admin_audit_events_page_idx ON admin_audit_events(occurred_at DESC,id DESC);
CREATE INDEX admin_audit_events_actor_idx ON admin_audit_events(actor_user_id,occurred_at DESC,id DESC);
CREATE INDEX admin_audit_events_target_idx ON admin_audit_events(target_type,target_id,occurred_at DESC,id DESC);
CREATE INDEX admin_audit_events_correlation_idx ON admin_audit_events(correlation_id);
