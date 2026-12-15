ALTER TABLE checkout_quotes
    ADD COLUMN idempotency_key varchar(128),
    ADD COLUMN request_fingerprint char(64);

CREATE UNIQUE INDEX checkout_quotes_customer_idempotency_idx
    ON checkout_quotes(customer_id,idempotency_key) WHERE idempotency_key IS NOT NULL;

CREATE TABLE checkout_campaign_aggregates (
    campaign_id uuid PRIMARY KEY,
    successful_cart_adds bigint NOT NULL DEFAULT 0 CHECK (successful_cart_adds >= 0),
    quotes_created bigint NOT NULL DEFAULT 0 CHECK (quotes_created >= 0),
    payment_attempts_started bigint NOT NULL DEFAULT 0 CHECK (payment_attempts_started >= 0),
    payment_attempts_failed bigint NOT NULL DEFAULT 0 CHECK (payment_attempts_failed >= 0),
    payment_attempts_captured bigint NOT NULL DEFAULT 0 CHECK (payment_attempts_captured >= 0),
    updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
);

CREATE TABLE checkout_campaign_payment_receipts (
    attempt_hash bytea PRIMARY KEY CHECK (octet_length(attempt_hash) = 32),
    campaign_id uuid NOT NULL,
    outcome text NOT NULL CHECK (outcome IN ('started','failed','captured')),
    updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
