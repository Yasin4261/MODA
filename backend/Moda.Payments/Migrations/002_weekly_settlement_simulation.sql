CREATE TABLE settlement_simulation_runs (
    id uuid PRIMARY KEY,
    window_start_date date NOT NULL,
    window_end_date date NOT NULL,
    time_zone text NOT NULL CHECK (time_zone = 'Europe/Istanbul'),
    starts_at_inclusive timestamptz NOT NULL,
    ends_at_exclusive timestamptz NOT NULL,
    currency text NOT NULL CHECK (currency = 'TRY'),
    commission_rate_basis_points integer NOT NULL DEFAULT 0 CHECK (commission_rate_basis_points = 0),
    commission_total_minor bigint NOT NULL DEFAULT 0 CHECK (commission_total_minor = 0),
    commission_policy text NOT NULL,
    post_first_year_policy text NOT NULL,
    provider_fees_calculated boolean NOT NULL DEFAULT false CHECK (provider_fees_calculated = false),
    provider_fees_deducted boolean NOT NULL DEFAULT false CHECK (provider_fees_deducted = false),
    money_transfer_executed boolean NOT NULL DEFAULT false CHECK (money_transfer_executed = false),
    gross_captured_minor bigint NOT NULL CHECK (gross_captured_minor >= 0),
    generated_by varchar(450) NOT NULL,
    generated_at timestamptz NOT NULL,
    UNIQUE (window_start_date, window_end_date),
    CHECK (window_end_date - window_start_date = 6),
    CHECK (extract(isodow FROM window_start_date) = 1),
    CHECK (ends_at_exclusive > starts_at_inclusive)
);
CREATE INDEX settlement_simulation_runs_generated_idx ON settlement_simulation_runs(generated_at DESC, id);

CREATE TABLE settlement_simulation_sellers (
    run_id uuid NOT NULL REFERENCES settlement_simulation_runs(id) ON DELETE RESTRICT,
    seller_id varchar(64) NOT NULL,
    gross_captured_minor bigint NOT NULL CHECK (gross_captured_minor >= 0),
    commission_minor bigint NOT NULL DEFAULT 0 CHECK (commission_minor = 0),
    gross_before_unknown_provider_fees_minor bigint NOT NULL CHECK (gross_before_unknown_provider_fees_minor = gross_captured_minor),
    seller_order_count integer NOT NULL CHECK (seller_order_count > 0),
    PRIMARY KEY (run_id, seller_id)
);

CREATE TABLE settlement_simulation_orders (
    run_id uuid NOT NULL REFERENCES settlement_simulation_runs(id) ON DELETE RESTRICT,
    order_id uuid NOT NULL,
    captured_at timestamptz NOT NULL,
    gross_captured_minor bigint NOT NULL CHECK (gross_captured_minor > 0),
    currency text NOT NULL CHECK (currency = 'TRY'),
    return_review_required boolean NOT NULL,
    PRIMARY KEY (run_id, order_id)
);
CREATE INDEX settlement_simulation_orders_review_idx ON settlement_simulation_orders(run_id, return_review_required, order_id);

CREATE TABLE settlement_simulation_seller_orders (
    run_id uuid NOT NULL,
    seller_order_id uuid NOT NULL,
    order_id uuid NOT NULL,
    seller_id varchar(64) NOT NULL,
    attempt_id uuid NOT NULL,
    gross_captured_minor bigint NOT NULL CHECK (gross_captured_minor > 0),
    commission_minor bigint NOT NULL DEFAULT 0 CHECK (commission_minor = 0),
    PRIMARY KEY (run_id, seller_order_id),
    FOREIGN KEY (run_id, seller_id) REFERENCES settlement_simulation_sellers(run_id, seller_id) ON DELETE RESTRICT,
    FOREIGN KEY (run_id, order_id) REFERENCES settlement_simulation_orders(run_id, order_id) ON DELETE RESTRICT
);

CREATE TABLE settlement_simulation_audit_events (
    id uuid PRIMARY KEY,
    run_id uuid NOT NULL REFERENCES settlement_simulation_runs(id) ON DELETE RESTRICT,
    actor_id varchar(450) NOT NULL,
    action text NOT NULL CHECK (action IN ('run-created', 'run-replayed')),
    correlation_id varchar(128) NULL,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE INDEX settlement_simulation_audit_run_idx ON settlement_simulation_audit_events(run_id, created_at DESC);
