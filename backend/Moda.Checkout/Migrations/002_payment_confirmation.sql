ALTER TABLE checkout_orders
    DROP CONSTRAINT checkout_orders_status_check,
    ADD CONSTRAINT checkout_orders_status_check
        CHECK (status IN ('reservation_pending', 'awaiting_payment', 'reservation_failed', 'expired', 'confirmed'));
ALTER TABLE checkout_orders ADD COLUMN payment_event_id varchar(160);
ALTER TABLE checkout_orders ADD COLUMN paid_at timestamptz;
CREATE UNIQUE INDEX checkout_orders_payment_event_idx
    ON checkout_orders (payment_event_id)
    WHERE payment_event_id IS NOT NULL;
ALTER TABLE checkout_orders ADD CONSTRAINT checkout_orders_paid_fields_check
    CHECK ((status = 'confirmed') = (payment_event_id IS NOT NULL AND paid_at IS NOT NULL));

ALTER TABLE seller_orders DROP CONSTRAINT seller_orders_status_check;
ALTER TABLE seller_orders ADD CONSTRAINT seller_orders_status_check
    CHECK (status IN ('reservation_pending', 'awaiting_payment', 'reservation_failed', 'expired', 'confirmed'));
