CREATE TABLE fulfillment_orders (
    order_id uuid PRIMARY KEY,
    customer_id text NOT NULL,
    source_status text NOT NULL CHECK (source_status = 'confirmed'),
    first_seen_at timestamptz NOT NULL DEFAULT clock_timestamp()
);

CREATE TABLE fulfillment_seller_orders (
    seller_order_id uuid PRIMARY KEY,
    order_id uuid NOT NULL REFERENCES fulfillment_orders(order_id) ON DELETE RESTRICT,
    seller_id text NOT NULL,
    seller_name text NOT NULL,
    UNIQUE (seller_order_id, order_id, seller_id)
);
CREATE INDEX fulfillment_seller_orders_order_idx ON fulfillment_seller_orders(order_id, seller_id);

CREATE TABLE fulfillment_order_items (
    order_item_id uuid PRIMARY KEY,
    seller_order_id uuid NOT NULL REFERENCES fulfillment_seller_orders(seller_order_id) ON DELETE RESTRICT,
    ordered_quantity integer NOT NULL CHECK (ordered_quantity > 0),
    UNIQUE (order_item_id, seller_order_id)
);

CREATE TABLE shipments (
    id uuid PRIMARY KEY,
    order_id uuid NOT NULL REFERENCES fulfillment_orders(order_id) ON DELETE RESTRICT,
    seller_order_id uuid NOT NULL,
    seller_id text NOT NULL,
    carrier text NOT NULL CHECK (length(carrier) BETWEEN 1 AND 80),
    tracking_number text NOT NULL CHECK (length(tracking_number) BETWEEN 1 AND 128),
    status text NOT NULL CHECK (status IN ('in_transit', 'delivered')),
    idempotency_key text NOT NULL CHECK (length(idempotency_key) BETWEEN 1 AND 128),
    payload_fingerprint char(64) NOT NULL,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    delivered_at timestamptz NULL,
    UNIQUE (seller_id, idempotency_key),
    UNIQUE (id, seller_order_id),
    FOREIGN KEY (seller_order_id, order_id, seller_id)
        REFERENCES fulfillment_seller_orders(seller_order_id, order_id, seller_id) ON DELETE RESTRICT,
    CHECK ((status = 'delivered') = (delivered_at IS NOT NULL))
);
CREATE INDEX shipments_order_idx ON shipments(order_id, created_at, id);
CREATE INDEX shipments_seller_order_idx ON shipments(seller_order_id, created_at, id);
CREATE UNIQUE INDEX shipments_seller_tracking_uidx ON shipments(seller_id, lower(tracking_number));

CREATE TABLE shipment_items (
    shipment_id uuid NOT NULL,
    seller_order_id uuid NOT NULL,
    order_item_id uuid NOT NULL,
    quantity integer NOT NULL CHECK (quantity > 0),
    PRIMARY KEY (shipment_id, order_item_id),
    FOREIGN KEY (shipment_id, seller_order_id) REFERENCES shipments(id, seller_order_id) ON DELETE RESTRICT,
    FOREIGN KEY (order_item_id, seller_order_id) REFERENCES fulfillment_order_items(order_item_id, seller_order_id) ON DELETE RESTRICT
);
CREATE INDEX shipment_items_order_item_idx ON shipment_items(order_item_id, shipment_id);

CREATE TABLE return_requests (
    id uuid PRIMARY KEY,
    order_id uuid NOT NULL REFERENCES fulfillment_orders(order_id) ON DELETE RESTRICT,
    customer_id text NOT NULL,
    idempotency_key text NOT NULL CHECK (length(idempotency_key) BETWEEN 1 AND 128),
    payload_fingerprint char(64) NOT NULL,
    reason text NOT NULL CHECK (length(reason) BETWEEN 1 AND 500),
    status text NOT NULL DEFAULT 'requested' CHECK (status = 'requested'),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    UNIQUE (customer_id, idempotency_key),
    UNIQUE (id, order_id)
);
CREATE INDEX return_requests_order_idx ON return_requests(order_id, created_at, id);

CREATE TABLE return_request_items (
    return_request_id uuid NOT NULL,
    order_id uuid NOT NULL,
    seller_order_id uuid NOT NULL,
    seller_id text NOT NULL,
    order_item_id uuid NOT NULL,
    quantity integer NOT NULL CHECK (quantity > 0),
    PRIMARY KEY (return_request_id, order_item_id),
    FOREIGN KEY (return_request_id, order_id) REFERENCES return_requests(id, order_id) ON DELETE RESTRICT,
    FOREIGN KEY (seller_order_id, order_id, seller_id)
        REFERENCES fulfillment_seller_orders(seller_order_id, order_id, seller_id) ON DELETE RESTRICT,
    FOREIGN KEY (order_item_id, seller_order_id) REFERENCES fulfillment_order_items(order_item_id, seller_order_id) ON DELETE RESTRICT
);
CREATE INDEX return_request_items_item_idx ON return_request_items(order_item_id, return_request_id);

CREATE TABLE fulfillment_audit_events (
    id uuid PRIMARY KEY,
    actor_type text NOT NULL CHECK (actor_type IN ('customer', 'seller', 'system')),
    actor_id text NOT NULL,
    action text NOT NULL,
    order_id uuid NULL,
    seller_order_id uuid NULL,
    resource_id uuid NULL,
    outcome text NOT NULL CHECK (outcome IN ('succeeded', 'denied', 'conflict')),
    reason_code text NULL,
    correlation_id text NULL,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE INDEX fulfillment_audit_events_order_idx ON fulfillment_audit_events(order_id, created_at DESC);
