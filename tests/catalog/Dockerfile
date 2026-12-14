FROM mcr.microsoft.com/playwright:v1.56.1-noble
WORKDIR /test
RUN npm install --no-audit --no-fund --save-exact playwright@1.56.1 pg@8.16.3
COPY tests/catalog/*.mjs .
COPY backend/Moda.Payments/Migrations/007_payment_exception_reason_codes.sql ./
COPY backend/Moda.Payments/Migrations/008_admin_order_timeline.sql ./
COPY backend/Moda.Payments/Migrations/009_admin_audit_search.sql ./
COPY backend/Moda.Payments/Migrations/010_payment_case_reference_safety.sql ./
COPY backend/Moda.Checkout/Migrations/004_order_is_synthetic.sql ./
COPY backend/Moda.Fulfillment/Migrations/002_synthetic_return_queue.sql ./
COPY backend/Moda.Checkout/Migrations/005_admin_order_timeline.sql ./
COPY backend/Moda.Checkout/Migrations/007_admin_case_reference_safety.sql ./
COPY backend/Moda.Fulfillment/Migrations/003_admin_order_timeline.sql ./
COPY backend/Moda.Fulfillment/Migrations/005_admin_case_reference_safety.sql ./
COPY backend/Moda.Identity/Migrations/014_admin_case_reference_safety.sql ./
ENTRYPOINT ["node", "journey.mjs"]
