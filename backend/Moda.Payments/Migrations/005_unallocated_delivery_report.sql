ALTER TABLE settlement_simulation_runs
    ADD COLUMN unallocated_delivery_minor bigint NOT NULL DEFAULT 0 CHECK (unallocated_delivery_minor >= 0);
ALTER TABLE settlement_simulation_orders
    ADD COLUMN unallocated_delivery_minor bigint NOT NULL DEFAULT 0 CHECK (unallocated_delivery_minor >= 0);
