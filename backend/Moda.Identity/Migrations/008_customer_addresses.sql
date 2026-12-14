CREATE TABLE customer_addresses (
    id uuid PRIMARY KEY,
    customer_id varchar(450) NOT NULL REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE,
    recipient varchar(160) NOT NULL CHECK (char_length(recipient) BETWEEN 1 AND 160),
    phone varchar(40) NOT NULL CHECK (char_length(phone) BETWEEN 1 AND 40),
    country_code char(2) NOT NULL DEFAULT 'TR' CHECK (country_code = 'TR'),
    city varchar(80) NOT NULL CHECK (char_length(city) BETWEEN 1 AND 80),
    district varchar(80) NOT NULL CHECK (char_length(district) BETWEEN 1 AND 80),
    neighborhood varchar(120) NOT NULL CHECK (char_length(neighborhood) BETWEEN 1 AND 120),
    postal_code varchar(12),
    address_line1 varchar(240) NOT NULL CHECK (char_length(address_line1) BETWEEN 1 AND 240),
    address_line2 varchar(240),
    delivery_instructions varchar(400),
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE INDEX customer_addresses_owner_updated_idx ON customer_addresses (customer_id, updated_at DESC, id);
