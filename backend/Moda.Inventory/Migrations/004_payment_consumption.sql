ALTER TABLE inventory_reservations ADD COLUMN consumed_event_id varchar(160);
CREATE UNIQUE INDEX inventory_reservations_consumed_event_idx
    ON inventory_reservations (consumed_event_id)
    WHERE consumed_event_id IS NOT NULL;
