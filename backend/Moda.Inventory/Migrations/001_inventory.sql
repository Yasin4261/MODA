CREATE TABLE offers (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    variant_id uuid NOT NULL,
    seller_id text NOT NULL,
    seller text NOT NULL,
    price_minor integer NOT NULL CHECK (price_minor > 0),
    stock integer NOT NULL CHECK (stock >= 0),
    version bigint NOT NULL DEFAULT 1,
    UNIQUE(variant_id, seller_id)
);
