CREATE TABLE product_translations (
    product_id uuid NOT NULL REFERENCES products(id) ON DELETE CASCADE,
    language text NOT NULL CHECK (language IN ('tr', 'en')),
    name text NOT NULL CHECK (length(btrim(name)) BETWEEN 1 AND 150),
    category text NOT NULL CHECK (length(btrim(category)) BETWEEN 1 AND 80),
    PRIMARY KEY (product_id, language)
);

CREATE INDEX product_translations_language_idx ON product_translations(language, product_id);
