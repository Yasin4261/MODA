CREATE TABLE payment_attempts (
    id uuid PRIMARY KEY,
    order_id uuid NOT NULL,
    customer_id varchar(450) NOT NULL,
    idempotency_key varchar(128) NOT NULL,
    request_fingerprint char(64) NOT NULL,
    provider text NOT NULL CHECK (provider = 'local_simulator'),
    status text NOT NULL CHECK (status IN ('pending', 'captured', 'failed', 'reconciliation_required')),
    amount_minor bigint NOT NULL CHECK (amount_minor > 0),
    currency text NOT NULL CHECK (currency = 'TRY'),
    expires_at timestamptz NOT NULL,
    captured_at timestamptz,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    UNIQUE (order_id, idempotency_key),
    CHECK ((status IN ('captured', 'reconciliation_required')) = (captured_at IS NOT NULL))
);
CREATE INDEX payment_attempts_due_idx ON payment_attempts (expires_at) WHERE status = 'pending';
CREATE UNIQUE INDEX payment_attempts_open_order_idx ON payment_attempts (order_id) WHERE status = 'pending';
CREATE UNIQUE INDEX payment_attempts_captured_order_idx ON payment_attempts (order_id)
    WHERE status IN ('captured', 'reconciliation_required');

CREATE TABLE payment_seller_splits (
    attempt_id uuid NOT NULL REFERENCES payment_attempts(id) ON DELETE RESTRICT,
    seller_order_id uuid NOT NULL,
    seller_id varchar(64) NOT NULL,
    gross_amount_minor bigint NOT NULL CHECK (gross_amount_minor > 0),
    commission_amount_minor bigint NOT NULL DEFAULT 0 CHECK (commission_amount_minor = 0),
    seller_amount_minor bigint NOT NULL CHECK (seller_amount_minor = gross_amount_minor),
    PRIMARY KEY (attempt_id, seller_order_id)
);

CREATE TABLE payment_events (
    event_id varchar(160) PRIMARY KEY,
    attempt_id uuid NOT NULL REFERENCES payment_attempts(id) ON DELETE RESTRICT,
    payload_hash char(64) NOT NULL,
    amount_minor bigint NOT NULL CHECK (amount_minor >= 0),
    currency varchar(8) NOT NULL CHECK (char_length(currency) BETWEEN 1 AND 8),
    outcome text NOT NULL CHECK (outcome IN ('captured', 'failed')),
    status text NOT NULL CHECK (status IN ('processing', 'processed', 'rejected', 'duplicate')),
    rejection_code varchar(80),
    received_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    processed_at timestamptz,
    CHECK ((status = 'rejected') = (rejection_code IS NOT NULL))
);
CREATE INDEX payment_events_attempt_idx ON payment_events (attempt_id, received_at DESC);
