ALTER TABLE admin_audit_events DROP CONSTRAINT admin_audit_events_outcome_check;
ALTER TABLE admin_audit_events ADD CONSTRAINT admin_audit_events_outcome_check
    CHECK (outcome IN ('succeeded','denied','conflict','not-found','invalid-reference'));
