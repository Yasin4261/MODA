ALTER TABLE offers
    ADD COLUMN reserved integer NOT NULL DEFAULT 0,
    ADD COLUMN is_active boolean NOT NULL DEFAULT true,
    ADD CONSTRAINT offers_reserved_nonnegative CHECK (reserved >= 0),
    ADD CONSTRAINT offers_reserved_within_stock CHECK (reserved <= stock);

CREATE TABLE inventory_reservations (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    order_id uuid NOT NULL UNIQUE,
    request_fingerprint text NOT NULL,
    status text NOT NULL CHECK (status IN ('pending', 'active', 'consumed', 'released', 'expired', 'rejected')),
    rejection_code text,
    expires_at timestamptz,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    CHECK (
        (status IN ('active', 'consumed', 'released', 'expired') AND expires_at IS NOT NULL)
        OR (status IN ('pending', 'rejected') AND expires_at IS NULL)
    ),
    CHECK ((status = 'rejected') = (rejection_code IS NOT NULL))
);

CREATE TABLE inventory_reservation_lines (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    reservation_id uuid NOT NULL REFERENCES inventory_reservations(id) ON DELETE RESTRICT,
    order_item_id uuid NOT NULL UNIQUE,
    offer_id uuid NOT NULL REFERENCES offers(id) ON DELETE RESTRICT,
    quantity integer NOT NULL CHECK (quantity > 0),
    unit_price_minor bigint NOT NULL CHECK (unit_price_minor > 0),
    currency text NOT NULL CHECK (currency = 'TRY'),
    expires_at timestamptz NOT NULL,
    status text NOT NULL CHECK (status IN ('active', 'consumed', 'released', 'expired')),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    UNIQUE (reservation_id, offer_id)
);

CREATE INDEX inventory_reservations_due_idx
    ON inventory_reservations (expires_at)
    WHERE status = 'active';

CREATE INDEX inventory_reservation_lines_due_idx
    ON inventory_reservation_lines (offer_id, expires_at)
    WHERE status = 'active';
