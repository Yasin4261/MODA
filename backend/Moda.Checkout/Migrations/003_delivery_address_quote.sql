ALTER TABLE checkout_quotes
    ADD COLUMN delivery_subtotal_minor bigint NOT NULL DEFAULT 0 CHECK (delivery_subtotal_minor >= 0),
    ADD COLUMN payable_total_minor bigint,
    ADD COLUMN test_delivery_fee_minor bigint NOT NULL DEFAULT 0 CHECK (test_delivery_fee_minor >= 0),
    ADD COLUMN synthetic_pricing boolean NOT NULL DEFAULT false,
    ADD COLUMN delivery_address_id uuid,
    ADD COLUMN delivery_address_version bigint,
    ADD COLUMN delivery_recipient varchar(160),
    ADD COLUMN delivery_phone varchar(40),
    ADD COLUMN delivery_country_code char(2),
    ADD COLUMN delivery_city varchar(80),
    ADD COLUMN delivery_district varchar(80),
    ADD COLUMN delivery_neighborhood varchar(120),
    ADD COLUMN delivery_postal_code varchar(12),
    ADD COLUMN delivery_address_line1 varchar(240),
    ADD COLUMN delivery_address_line2 varchar(240),
    ADD COLUMN delivery_instructions varchar(400);
UPDATE checkout_quotes SET payable_total_minor=merchandise_subtotal_minor;
ALTER TABLE checkout_quotes ALTER COLUMN payable_total_minor SET NOT NULL;
ALTER TABLE checkout_quotes ADD CONSTRAINT checkout_quotes_total_check
    CHECK (payable_total_minor = merchandise_subtotal_minor + delivery_subtotal_minor);

ALTER TABLE checkout_orders
    ADD COLUMN delivery_subtotal_minor bigint NOT NULL DEFAULT 0 CHECK (delivery_subtotal_minor >= 0),
    ADD COLUMN payable_total_minor bigint,
    ADD COLUMN synthetic_pricing boolean NOT NULL DEFAULT false,
    ADD COLUMN delivery_address_id uuid,
    ADD COLUMN delivery_address_version bigint,
    ADD COLUMN delivery_recipient varchar(160),
    ADD COLUMN delivery_phone varchar(40),
    ADD COLUMN delivery_country_code char(2),
    ADD COLUMN delivery_city varchar(80),
    ADD COLUMN delivery_district varchar(80),
    ADD COLUMN delivery_neighborhood varchar(120),
    ADD COLUMN delivery_postal_code varchar(12),
    ADD COLUMN delivery_address_line1 varchar(240),
    ADD COLUMN delivery_address_line2 varchar(240),
    ADD COLUMN delivery_instructions varchar(400);
UPDATE checkout_orders SET payable_total_minor=merchandise_subtotal_minor;
ALTER TABLE checkout_orders ALTER COLUMN payable_total_minor SET NOT NULL;
ALTER TABLE checkout_orders ADD CONSTRAINT checkout_orders_total_check
    CHECK (payable_total_minor = merchandise_subtotal_minor + delivery_subtotal_minor);

ALTER TABLE seller_orders
    ADD COLUMN delivery_fee_minor bigint NOT NULL DEFAULT 0 CHECK (delivery_fee_minor >= 0);
