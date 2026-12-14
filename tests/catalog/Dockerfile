FROM mcr.microsoft.com/playwright:v1.56.1-noble
WORKDIR /test
RUN npm install --no-audit --no-fund --save-exact playwright@1.56.1 pg@8.16.3
COPY tests/catalog/*.mjs .
COPY backend/Moda.Payments/Migrations/007_payment_exception_reason_codes.sql ./
ENTRYPOINT ["node", "journey.mjs"]
