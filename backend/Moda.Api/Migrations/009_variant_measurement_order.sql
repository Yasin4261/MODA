ALTER TABLE variant_measurements ADD COLUMN sort_order integer;

WITH ordered_measurements AS (
    SELECT variant_id, measurement_key,
        row_number() OVER (PARTITION BY variant_id ORDER BY measurement_key) - 1 AS sort_order
    FROM variant_measurements
)
UPDATE variant_measurements AS measurement
SET sort_order = ordered_measurements.sort_order
FROM ordered_measurements
WHERE measurement.variant_id = ordered_measurements.variant_id
    AND measurement.measurement_key = ordered_measurements.measurement_key;

ALTER TABLE variant_measurements
    ALTER COLUMN sort_order SET NOT NULL,
    ADD CONSTRAINT variant_measurements_sort_order_nonnegative CHECK (sort_order >= 0),
    ADD CONSTRAINT variant_measurements_variant_sort_order_unique UNIQUE (variant_id, sort_order);
