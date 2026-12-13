CREATE TABLE carts (
    id uuid PRIMARY KEY,
    customer_id varchar(450) NOT NULL,
    version bigint NOT NULL DEFAULT 0 CHECK (version >= 0),
    is_active boolean NOT NULL DEFAULT true,
    locked_order_id uuid,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE UNIQUE INDEX carts_one_active_per_customer_idx ON carts (customer_id) WHERE is_active;

CREATE TABLE cart_items (
    id uuid PRIMARY KEY,
    cart_id uuid NOT NULL REFERENCES carts(id) ON DELETE CASCADE,
    offer_id uuid NOT NULL,
    quantity integer NOT NULL CHECK (quantity > 0),
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    UNIQUE (cart_id, offer_id)
);
CREATE INDEX cart_items_cart_idx ON cart_items (cart_id, id);

CREATE TABLE checkout_quotes (
    id uuid PRIMARY KEY,
    customer_id varchar(450) NOT NULL,
    cart_id uuid NOT NULL REFERENCES carts(id) ON DELETE RESTRICT,
    cart_version bigint NOT NULL CHECK (cart_version >= 0),
    currency text NOT NULL CHECK (currency = 'TRY'),
    merchandise_subtotal_minor bigint NOT NULL CHECK (merchandise_subtotal_minor > 0),
    issued_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    CHECK (expires_at > issued_at)
);
CREATE INDEX checkout_quotes_customer_idx ON checkout_quotes (customer_id, issued_at DESC);
CREATE INDEX checkout_quotes_expiry_idx ON checkout_quotes (expires_at);

CREATE TABLE checkout_quote_lines (
    id uuid PRIMARY KEY,
    quote_id uuid NOT NULL REFERENCES checkout_quotes(id) ON DELETE CASCADE,
    offer_id uuid NOT NULL,
    variant_id uuid NOT NULL,
    seller_id varchar(64) NOT NULL,
    seller_name varchar(160) NOT NULL,
    product_name varchar(200) NOT NULL,
    variant_label varchar(240) NOT NULL,
    quantity integer NOT NULL CHECK (quantity > 0),
    unit_price_minor bigint NOT NULL CHECK (unit_price_minor > 0),
    currency text NOT NULL CHECK (currency = 'TRY'),
    line_subtotal_minor bigint NOT NULL CHECK (line_subtotal_minor > 0),
    UNIQUE (quote_id, offer_id)
);
CREATE INDEX checkout_quote_lines_quote_idx ON checkout_quote_lines (quote_id, seller_id, offer_id);

CREATE TABLE checkout_orders (
    id uuid PRIMARY KEY,
    customer_id varchar(450) NOT NULL,
    idempotency_key varchar(128) NOT NULL,
    request_fingerprint char(64) NOT NULL,
    quote_id uuid NOT NULL UNIQUE REFERENCES checkout_quotes(id) ON DELETE RESTRICT,
    cart_id uuid NOT NULL REFERENCES carts(id) ON DELETE RESTRICT,
    cart_version bigint NOT NULL,
    status text NOT NULL CHECK (status IN ('reservation_pending', 'awaiting_payment', 'reservation_failed', 'expired')),
    currency text NOT NULL CHECK (currency = 'TRY'),
    merchandise_subtotal_minor bigint NOT NULL CHECK (merchandise_subtotal_minor > 0),
    reservation_id uuid,
    reservation_expires_at timestamptz,
    failure_code varchar(80),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    UNIQUE (customer_id, idempotency_key),
    CHECK ((status = 'reservation_failed') = (failure_code IS NOT NULL)),
    CHECK (status <> 'awaiting_payment' OR (reservation_id IS NOT NULL AND reservation_expires_at IS NOT NULL))
);
CREATE INDEX checkout_orders_customer_idx ON checkout_orders (customer_id, created_at DESC);
CREATE INDEX checkout_orders_expiry_idx ON checkout_orders (reservation_expires_at)
    WHERE status = 'awaiting_payment';

ALTER TABLE carts ADD CONSTRAINT carts_locked_order_fk
    FOREIGN KEY (locked_order_id) REFERENCES checkout_orders(id) ON DELETE SET NULL;

CREATE TABLE seller_orders (
    id uuid PRIMARY KEY,
    order_id uuid NOT NULL REFERENCES checkout_orders(id) ON DELETE CASCADE,
    seller_id varchar(64) NOT NULL,
    seller_name varchar(160) NOT NULL,
    status text NOT NULL CHECK (status IN ('reservation_pending', 'awaiting_payment', 'reservation_failed', 'expired')),
    merchandise_subtotal_minor bigint NOT NULL CHECK (merchandise_subtotal_minor > 0),
    UNIQUE (order_id, seller_id)
);
CREATE INDEX seller_orders_order_idx ON seller_orders (order_id, seller_id);

CREATE TABLE checkout_order_items (
    id uuid PRIMARY KEY,
    seller_order_id uuid NOT NULL REFERENCES seller_orders(id) ON DELETE CASCADE,
    offer_id uuid NOT NULL,
    variant_id uuid NOT NULL,
    product_name varchar(200) NOT NULL,
    variant_label varchar(240) NOT NULL,
    quantity integer NOT NULL CHECK (quantity > 0),
    unit_price_minor bigint NOT NULL CHECK (unit_price_minor > 0),
    currency text NOT NULL CHECK (currency = 'TRY'),
    line_subtotal_minor bigint NOT NULL CHECK (line_subtotal_minor > 0),
    UNIQUE (seller_order_id, offer_id)
);
CREATE INDEX checkout_order_items_seller_order_idx ON checkout_order_items (seller_order_id, id);

CREATE TABLE reservation_commands (
    order_id uuid PRIMARY KEY REFERENCES checkout_orders(id) ON DELETE CASCADE,
    command jsonb NOT NULL,
    attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
    next_attempt_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    lease_until timestamptz,
    completed_at timestamptz,
    last_error_code varchar(80),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    CHECK ((completed_at IS NULL) OR (lease_until IS NULL))
);
CREATE INDEX reservation_commands_due_idx ON reservation_commands (next_attempt_at, created_at)
    WHERE completed_at IS NULL;
