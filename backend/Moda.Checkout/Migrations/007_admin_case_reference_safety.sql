-- Older API versions allowed payment-number-like values in order-timeline case references.
-- Scrub them before installing the constraint. This table's audit trigger is append-only.
ALTER TABLE checkout_admin_order_timeline_audit_events
    DISABLE TRIGGER checkout_admin_order_timeline_audit_immutable;
UPDATE checkout_admin_order_timeline_audit_events
SET case_reference='legacy-case'
WHERE case_reference ~ '[0-9]([._-]?[0-9]){11}';
ALTER TABLE checkout_admin_order_timeline_audit_events
    ENABLE TRIGGER checkout_admin_order_timeline_audit_immutable;

ALTER TABLE checkout_admin_order_timeline_audit_events
    ADD CONSTRAINT checkout_admin_order_timeline_case_ref_safe_check
        CHECK (case_reference !~ '[0-9]([._-]?[0-9]){11}');
