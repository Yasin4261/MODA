-- Payment idempotency keys belong to a customer, not only to a single order.
-- Existing duplicate customer/key pairs must be resolved before this migration can apply.
CREATE UNIQUE INDEX payment_attempts_customer_idempotency_uidx
    ON payment_attempts (customer_id, idempotency_key);
