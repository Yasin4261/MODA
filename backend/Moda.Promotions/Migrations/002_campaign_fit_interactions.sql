ALTER TABLE share_links ADD COLUMN category_id uuid NULL;
ALTER TABLE share_links ADD COLUMN category_name varchar(80) NULL;
CREATE TABLE campaign_fit_aggregates (
    campaign_id uuid NOT NULL REFERENCES share_links(id) ON DELETE CASCADE,
    selected_variant_id uuid NOT NULL,
    selected_variant_label varchar(240) NOT NULL,
    size_selection_count bigint NOT NULL DEFAULT 0 CHECK (size_selection_count >= 0),
    measurement_guide_open_count bigint NOT NULL DEFAULT 0 CHECK (measurement_guide_open_count >= 0),
    PRIMARY KEY (campaign_id, selected_variant_id)
);
