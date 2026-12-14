CREATE TABLE share_links (
    id uuid PRIMARY KEY,
    seller_id text NOT NULL,
    offer_id uuid NOT NULL,
    variant_id uuid NOT NULL,
    product_slug varchar(120) NOT NULL,
    channel text NOT NULL CHECK (channel IN ('instagram', 'tiktok')),
    campaign_code_hash bytea NOT NULL UNIQUE CHECK (octet_length(campaign_code_hash) = 32),
    product_page_loads bigint NOT NULL DEFAULT 0 CHECK (product_page_loads >= 0),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    revoked_at timestamptz NULL
);

CREATE INDEX share_links_seller_created_idx ON share_links (seller_id, created_at DESC);
CREATE INDEX share_links_campaign_active_idx ON share_links (campaign_code_hash, variant_id) WHERE revoked_at IS NULL;
