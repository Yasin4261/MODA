ALTER TABLE share_links
    ADD COLUMN product_id uuid;

CREATE INDEX share_links_product_campaign_idx ON share_links(product_id,revoked_at);
