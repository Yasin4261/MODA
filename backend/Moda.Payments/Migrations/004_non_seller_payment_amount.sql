ALTER TABLE payment_attempts
    ADD COLUMN non_seller_amount_minor bigint NOT NULL DEFAULT 0 CHECK (non_seller_amount_minor >= 0);
