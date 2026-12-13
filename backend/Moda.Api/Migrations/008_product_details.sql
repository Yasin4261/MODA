ALTER TABLE product_translations
    ADD COLUMN color text,
    ADD COLUMN material text,
    ADD COLUMN description text,
    ADD COLUMN measurement_method text;

CREATE TABLE variant_measurements (
    variant_id uuid NOT NULL REFERENCES variants(id) ON DELETE CASCADE,
    measurement_key text NOT NULL CHECK (measurement_key ~ '^[a-z][a-z0-9_-]{0,39}$'),
    label_tr text NOT NULL CHECK (length(btrim(label_tr)) BETWEEN 1 AND 80),
    label_en text NOT NULL CHECK (length(btrim(label_en)) BETWEEN 1 AND 80),
    value_cm numeric(8,2) NOT NULL CHECK (value_cm > 0 AND value_cm <= 1000),
    PRIMARY KEY (variant_id, measurement_key)
);
