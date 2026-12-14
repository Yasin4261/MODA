ALTER TABLE carts
    ADD COLUMN campaign_id uuid NULL,
    ADD COLUMN campaign_capture_closed boolean NOT NULL DEFAULT false;

ALTER TABLE checkout_quotes ADD COLUMN campaign_id uuid NULL;
ALTER TABLE checkout_orders ADD COLUMN campaign_id uuid NULL;

UPDATE carts c SET campaign_capture_closed=true
WHERE EXISTS (SELECT 1 FROM cart_items i WHERE i.cart_id=c.id);

CREATE INDEX checkout_orders_paid_campaign_idx
    ON checkout_orders (campaign_id, paid_at)
    WHERE campaign_id IS NOT NULL AND status='confirmed' AND paid_at IS NOT NULL;
