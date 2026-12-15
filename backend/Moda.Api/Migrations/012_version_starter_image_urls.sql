-- Starter photo files can be replaced without changing their static paths.
-- Bump each persisted image URL so browsers request the updated asset bytes.
UPDATE product_images AS image
SET url = '/catalog/canvas-tote.jpg?v=2'
FROM products AS product
WHERE image.product_id = product.id
  AND product.slug = 'canvas-tote'
  AND image.url = '/catalog/canvas-tote.jpg';

UPDATE product_images AS image
SET url = '/catalog/cotton-overshirt.jpg?v=2'
FROM products AS product
WHERE image.product_id = product.id
  AND product.slug = 'cotton-overshirt'
  AND image.url = '/catalog/cotton-overshirt.jpg';
