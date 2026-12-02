ALTER TABLE products
    ADD COLUMN status text NOT NULL DEFAULT 'published'
        CHECK (status IN ('draft', 'published', 'archived')),
    ADD COLUMN updated_at timestamptz NOT NULL DEFAULT now();

ALTER TABLE variants ADD COLUMN active boolean NOT NULL DEFAULT true;
ALTER TABLE variants DROP CONSTRAINT IF EXISTS variants_product_id_label_key;
CREATE UNIQUE INDEX variants_active_label_unique ON variants(product_id, label) WHERE active;

CREATE TABLE product_images (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    product_id uuid NOT NULL REFERENCES products(id) ON DELETE CASCADE,
    url text NOT NULL CHECK (length(url) BETWEEN 1 AND 2048),
    alt_text text NOT NULL CHECK (length(btrim(alt_text)) BETWEEN 1 AND 300),
    sort_order integer NOT NULL CHECK (sort_order >= 0),
    UNIQUE (product_id, sort_order)
);
CREATE INDEX product_images_product_sort_idx ON product_images(product_id, sort_order);

INSERT INTO product_images(id, product_id, url, alt_text, sort_order)
SELECT 'df5632b0-2785-52a0-b96b-6d84487aca01'::uuid, id, '/catalog/canvas-tote.jpg', 'Canvas tote bag', 0
FROM products WHERE slug='canvas-tote'
ON CONFLICT (id) DO NOTHING;
INSERT INTO product_images(id, product_id, url, alt_text, sort_order)
SELECT 'df5632b0-2785-52a0-b96b-6d84487aca02'::uuid, id, '/catalog/cotton-overshirt.jpg', 'Cotton overshirt', 0
FROM products WHERE slug='cotton-overshirt'
ON CONFLICT (id) DO NOTHING;
INSERT INTO product_images(id, product_id, url, alt_text, sort_order)
SELECT 'df5632b0-2785-52a0-b96b-6d84487aca03'::uuid, id, '/catalog/everyday-sneakers.jpg', 'Everyday sneakers', 0
FROM products WHERE slug='everyday-sneakers'
ON CONFLICT (id) DO NOTHING;

CREATE TABLE product_drafts (
    product_id uuid PRIMARY KEY REFERENCES products(id) ON DELETE CASCADE,
    content jsonb NOT NULL CHECK (jsonb_typeof(content) = 'object'),
    updated_at timestamptz NOT NULL DEFAULT now()
);
