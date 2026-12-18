CREATE TABLE product_reviews (
    id uuid PRIMARY KEY,
    customer_id text NOT NULL CHECK (length(customer_id) BETWEEN 1 AND 450),
    order_item_id uuid NOT NULL UNIQUE,
    product_id uuid NOT NULL,
    rating integer NOT NULL CHECK (rating BETWEEN 1 AND 5),
    comment text NOT NULL CHECK (length(btrim(comment)) BETWEEN 1 AND 1000),
    status text NOT NULL CHECK (status IN ('pending', 'approved', 'rejected')),
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX product_reviews_public_idx ON product_reviews(product_id, id) WHERE status='approved';
CREATE INDEX product_reviews_pending_idx ON product_reviews(id) WHERE status='pending';

CREATE TABLE review_moderation_events (
    id uuid PRIMARY KEY,
    review_id uuid NOT NULL,
    actor_id text NOT NULL CHECK (length(actor_id) BETWEEN 1 AND 450),
    decision text NOT NULL CHECK (decision IN ('approved', 'rejected')),
    review_version bigint NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    UNIQUE(review_id, review_version)
);
