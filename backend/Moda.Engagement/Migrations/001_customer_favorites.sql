CREATE TABLE customer_favorites (
    customer_id text NOT NULL CHECK (length(customer_id) BETWEEN 1 AND 450),
    product_id uuid NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (customer_id, product_id)
);
