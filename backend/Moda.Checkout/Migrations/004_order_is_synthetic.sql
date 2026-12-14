ALTER TABLE checkout_orders
    ADD COLUMN is_synthetic boolean NOT NULL DEFAULT false;

CREATE FUNCTION protect_checkout_order_is_synthetic()
RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.is_synthetic IS DISTINCT FROM OLD.is_synthetic THEN
        RAISE EXCEPTION 'checkout_orders.is_synthetic is immutable'
            USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER checkout_orders_is_synthetic_immutable
    BEFORE UPDATE OF is_synthetic ON checkout_orders
    FOR EACH ROW EXECUTE FUNCTION protect_checkout_order_is_synthetic();
