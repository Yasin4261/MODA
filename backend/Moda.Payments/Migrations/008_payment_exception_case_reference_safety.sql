-- A syntactically valid case reference must not store a card-like numeric run.
-- Migration 007 scrubbed historical values before adding the base format check.
ALTER TABLE payment_admin_audit_events
    ADD CONSTRAINT payment_admin_audit_events_case_reference_no_payment_number_check
        CHECK (case_reference !~ '[0-9]([._-]?[0-9]){11}');
