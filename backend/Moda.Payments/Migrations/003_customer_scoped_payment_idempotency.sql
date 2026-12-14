-- Payment idempotency keys belong to a customer, not only to a single order.
-- Existing duplicate customer/key pairs must be resolved before this migration can apply.
DO $migration$
DECLARE
    duplicate_pairs bigint;
BEGIN
    SELECT COUNT(*) INTO duplicate_pairs
    FROM (
        SELECT customer_id,idempotency_key
        FROM payment_attempts
        GROUP BY customer_id,idempotency_key
        HAVING COUNT(*) > 1
    ) duplicates;

    IF duplicate_pairs > 0 THEN
        RAISE EXCEPTION 'Cannot apply customer-scoped payment idempotency: found % duplicate customer/key pairs.',
            duplicate_pairs
            USING HINT = 'Inspect payment_attempts grouped by customer_id and idempotency_key, reconcile each attempt history, then retry the migration.';
    END IF;
END
$migration$;

CREATE UNIQUE INDEX payment_attempts_customer_idempotency_uidx
    ON payment_attempts (customer_id, idempotency_key);
