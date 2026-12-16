# Service test suite

The opt-in `service-tests` Compose profile runs .NET 10 unit tests, including Identity email log privacy, and PostgreSQL adapter suites against the Inventory, Checkout, and Payments database services. Each test creates and drops a uniquely named schema, so it does not reuse service tables or fixtures.

Run against a separate Compose project to keep the test database volumes isolated:

```sh
docker compose -p moda-service-tests -f compose.yaml -f compose.service-tests.yaml --profile service-tests run --build --rm service-tests
docker compose -p moda-service-tests -f compose.yaml -f compose.service-tests.yaml down --volumes
```

The test runner joins the Compose network and receives the three database connection strings from the matching Compose passwords. The profile is explicit; ordinary `docker compose up` does not start the test runner.

For CI on an already running base Compose stack, run:

```sh
docker compose -f compose.yaml -f compose.service-tests.yaml --profile service-tests run --build --rm service-tests
```
