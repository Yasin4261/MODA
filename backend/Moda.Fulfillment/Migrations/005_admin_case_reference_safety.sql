-- Replace payment-number-like case references recorded before application validation
-- rejected them. The two event tables are append-only, so briefly disable their
-- immutability triggers while scrubbing the existing rows.
UPDATE fulfillment_admin_audit_events
SET case_reference='legacy-case'
WHERE case_reference ~ '[0-9]([._-]?[0-9]){11}';

ALTER TABLE fulfillment_admin_order_timeline_audit_events
    DISABLE TRIGGER fulfillment_admin_order_timeline_audit_immutable;
UPDATE fulfillment_admin_order_timeline_audit_events
SET case_reference='legacy-case'
WHERE case_reference ~ '[0-9]([._-]?[0-9]){11}';
ALTER TABLE fulfillment_admin_order_timeline_audit_events
    ENABLE TRIGGER fulfillment_admin_order_timeline_audit_immutable;

ALTER TABLE fulfillment_admin_audit_search_events
    DISABLE TRIGGER fulfillment_admin_audit_search_events_immutable;
UPDATE fulfillment_admin_audit_search_events
SET case_reference='legacy-case'
WHERE case_reference ~ '[0-9]([._-]?[0-9]){11}';
ALTER TABLE fulfillment_admin_audit_search_events
    ENABLE TRIGGER fulfillment_admin_audit_search_events_immutable;

ALTER TABLE fulfillment_admin_audit_events
    ADD CONSTRAINT fulfill_return_case_ref_safe
        CHECK (case_reference !~ '[0-9]([._-]?[0-9]){11}');

ALTER TABLE fulfillment_admin_order_timeline_audit_events
    ADD CONSTRAINT fulfill_timeline_case_ref_safe
        CHECK (case_reference !~ '[0-9]([._-]?[0-9]){11}');

ALTER TABLE fulfillment_admin_audit_search_events
    ADD CONSTRAINT fulfill_search_case_ref_safe
        CHECK (case_reference !~ '[0-9]([._-]?[0-9]){11}');
