CREATE TABLE catalog_categories (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    category_key text NOT NULL UNIQUE CHECK (length(btrim(category_key)) BETWEEN 1 AND 80)
);

INSERT INTO catalog_categories(category_key)
SELECT DISTINCT lower(regexp_replace(btrim(COALESCE(t.category, p.category)), '\s+', ' ', 'g'))
FROM products p
LEFT JOIN product_translations t ON t.product_id=p.id AND t.language='tr'
ON CONFLICT(category_key) DO NOTHING;

ALTER TABLE products ADD COLUMN category_id uuid;

UPDATE products p SET category_id=c.id
FROM catalog_categories c
WHERE c.category_key=lower(regexp_replace(btrim(COALESCE(
    (SELECT t.category FROM product_translations t WHERE t.product_id=p.id AND t.language='tr'), p.category)), '\s+', ' ', 'g'));

ALTER TABLE products ALTER COLUMN category_id SET NOT NULL;
ALTER TABLE products ADD CONSTRAINT products_category_id_fk
    FOREIGN KEY (category_id) REFERENCES catalog_categories(id) ON DELETE RESTRICT;
CREATE INDEX products_category_id_idx ON products(category_id);
