-- Scrub payment-number-like case references created after the earlier format
-- migrations, then prevent new values in every Payments Admin audit table.
UPDATE payment_admin_audit_events
SET case_reference='legacy-case'
WHERE case_reference ~ '[0-9]([._-]?[0-9]){11}';

ALTER TABLE payments_admin_order_timeline_audit_events DISABLE TRIGGER USER;
UPDATE payments_admin_order_timeline_audit_events
SET case_reference='legacy-case'
WHERE case_reference ~ '[0-9]([._-]?[0-9]){11}';
ALTER TABLE payments_admin_order_timeline_audit_events ENABLE TRIGGER USER;

ALTER TABLE payments_admin_audit_search_events DISABLE TRIGGER USER;
UPDATE payments_admin_audit_search_events
SET case_reference='legacy-case'
WHERE case_reference ~ '[0-9]([._-]?[0-9]){11}';
ALTER TABLE payments_admin_audit_search_events ENABLE TRIGGER USER;

ALTER TABLE payment_admin_audit_events
    ADD CONSTRAINT payment_admin_audit_events_case_reference_no_payment_number_check
        CHECK (case_reference !~ '[0-9]([._-]?[0-9]){11}');

ALTER TABLE payments_admin_order_timeline_audit_events
    ADD CONSTRAINT payments_admin_order_timeline_audit_events_case_reference_no_payment_number_check
        CHECK (case_reference !~ '[0-9]([._-]?[0-9]){11}');

ALTER TABLE payments_admin_audit_search_events
    ADD CONSTRAINT payments_admin_audit_search_events_case_reference_no_payment_number_check
        CHECK (case_reference !~ '[0-9]([._-]?[0-9]){11}');
