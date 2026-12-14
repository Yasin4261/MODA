CREATE TABLE seller_catalog_requests (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    seller_id varchar(64) NOT NULL CHECK (length(btrim(seller_id)) > 0),
    submitted_by varchar(450) NOT NULL CHECK (length(btrim(submitted_by)) > 0),
    submission_key uuid NOT NULL,
    revision_key uuid,
    revision integer NOT NULL DEFAULT 0 CHECK (revision >= 0),
    status varchar(32) NOT NULL DEFAULT 'pending'
        CHECK (status IN ('pending', 'changes_required', 'matched', 'draft_created')),
    brand varchar(200) NOT NULL CHECK (length(btrim(brand)) BETWEEN 1 AND 200),
    model varchar(240) NOT NULL CHECK (length(btrim(model)) BETWEEN 1 AND 240),
    color varchar(120) NOT NULL CHECK (length(btrim(color)) BETWEEN 1 AND 120),
    category varchar(120) NOT NULL CHECK (length(btrim(category)) BETWEEN 1 AND 120),
    suggested_name varchar(240) NOT NULL CHECK (length(btrim(suggested_name)) BETWEEN 1 AND 240),
    suggested_description varchar(5000) NOT NULL CHECK (length(btrim(suggested_description)) BETWEEN 1 AND 5000),
    measurement_method varchar(1500) NOT NULL CHECK (length(btrim(measurement_method)) BETWEEN 1 AND 1500),
    variants jsonb NOT NULL CHECK (jsonb_typeof(variants) = 'array' AND jsonb_array_length(variants) BETWEEN 1 AND 50),
    images jsonb NOT NULL CHECK (jsonb_typeof(images) = 'array' AND jsonb_array_length(images) BETWEEN 1 AND 12),
    dedupe_fingerprint char(64) NOT NULL CHECK (dedupe_fingerprint ~ '^[0-9a-f]{64}$'),
    payload_hash char(64) NOT NULL CHECK (payload_hash ~ '^[0-9a-f]{64}$'),
    rights_attested_by varchar(450) NOT NULL CHECK (length(btrim(rights_attested_by)) > 0),
    rights_attested_at timestamptz NOT NULL,
    image_rights_reviewed_by varchar(450),
    image_rights_reviewed_at timestamptz,
    matched_product_id uuid REFERENCES products(id) ON DELETE RESTRICT,
    decision_by varchar(450),
    decision_at timestamptz,
    decision_reason varchar(1000),
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    UNIQUE (seller_id, submission_key),
    UNIQUE (seller_id, dedupe_fingerprint),
    CHECK ((status IN ('matched', 'draft_created')) = (matched_product_id IS NOT NULL)),
    CHECK ((decision_by IS NULL) = (decision_at IS NULL)),
    CHECK ((image_rights_reviewed_by IS NULL) = (image_rights_reviewed_at IS NULL)),
    CHECK (decision_reason IS NULL OR length(decision_reason) <= 1000)
);
CREATE INDEX seller_catalog_requests_queue_idx ON seller_catalog_requests(status, created_at, id);
CREATE INDEX seller_catalog_requests_seller_idx ON seller_catalog_requests(seller_id, created_at DESC, id DESC);

CREATE TABLE seller_catalog_request_events (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    request_id uuid NOT NULL REFERENCES seller_catalog_requests(id) ON DELETE CASCADE,
    seller_id varchar(64) NOT NULL CHECK (length(btrim(seller_id)) > 0),
    revision integer NOT NULL CHECK (revision >= 0),
    actor_type varchar(16) NOT NULL CHECK (actor_type IN ('seller', 'admin')),
    actor_id varchar(450) NOT NULL CHECK (length(btrim(actor_id)) > 0),
    action varchar(40) NOT NULL CHECK (action IN ('submitted', 'revised', 'matched', 'draft-created', 'changes-requested')),
    idempotency_operation varchar(16) CHECK (idempotency_operation IS NULL OR idempotency_operation IN ('submit', 'revise')),
    idempotency_key uuid,
    payload_hash char(64) CHECK (payload_hash IS NULL OR payload_hash ~ '^[0-9a-f]{64}$'),
    reason varchar(1000),
    payload jsonb NOT NULL CHECK (jsonb_typeof(payload) = 'object'),
    occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    CHECK ((idempotency_operation IS NULL) = (idempotency_key IS NULL)),
    CHECK ((idempotency_key IS NULL) = (payload_hash IS NULL)),
    UNIQUE (seller_id, idempotency_operation, idempotency_key)
);
CREATE INDEX seller_catalog_request_events_request_idx ON seller_catalog_request_events(request_id, occurred_at, id);
