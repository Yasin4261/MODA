FROM mcr.microsoft.com/playwright:v1.56.1-noble
WORKDIR /test
RUN npm install --no-audit --no-fund --save-exact playwright@1.56.1
COPY tests/catalog/journey.mjs .
ENTRYPOINT ["node", "journey.mjs"]
