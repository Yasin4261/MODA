# Observability

MODA services emit HTTP request metrics and distributed traces through OpenTelemetry. The OTLP exporter uses standard environment variables and has no vendor-specific SDK. It is disabled unless `OTEL_EXPORTER_OTLP_ENDPOINT` is set. The normal Compose stack does not define an exporter endpoint or start a collector.

## Local collector

Start the optional, network-private debug collector with:

```sh
docker compose -f compose.yaml -f compose.telemetry.yaml --profile telemetry up --build -d --wait
```

The overlay points services at the collector on the internal Compose network and publishes no collector port. To stop it, run the same files and profile with `down`; database volumes are preserved unless `--volumes` is added. The debug exporter writes telemetry to collector logs.

For another OTLP destination, set `OTEL_EXPORTER_OTLP_ENDPOINT` and `OTEL_EXPORTER_OTLP_PROTOCOL` (usually `grpc` or `http/protobuf`) in the service environment. Use `OTEL_EXPORTER_OTLP_HEADERS` or the provider's secret mechanism for authentication; never put credentials in the endpoint URL, repository, or an issue. A Collector can also receive OTLP and apply routing, filtering, and retry policy before forwarding data. Export to a non-local destination only when an operator configures it.

`MODA_TELEMETRY_TRACE_RATIO` is a finite value from `0` to `1`; the default is `0.05`. The ratio sampler bases decisions on the trace ID and ignores a remote parent's sampled flag. Use `1` only for short local diagnostics. Both OpenTelemetry and the .NET runtime use a `traceparent` only propagator. Incoming and outgoing baggage and `tracestate` are discarded even when sampling is off. Activity `tracestate` is also cleared at start and end as defense in depth.

## Signals and privacy

Service names are fixed: `moda-api`, `moda-identity`, `moda-inventory`, `moda-checkout`, `moda-payments`, `moda-fulfillment`, and `moda-promotions`. Resource identity is built only from those names and SDK metadata; arbitrary `OTEL_RESOURCE_ATTRIBUTES` values are ignored.

The emitted signals are limited to:

- HTTP server request duration and active-request metrics. The duration metric retains only the bounded HTTP method and response status; active requests retain only the method.
- HTTP server and outgoing HTTP client spans. Span names are generic. Instrumentation attributes and status descriptions are removed; only a normalized method and numeric response status remain. Exception recording and log export are disabled.
- Checkout reservation worker item counts (`moda.checkout.reservation.work.count`) and durations (`moda.checkout.reservation.work.duration`). Their only dimension is the fixed result set: `completed`, `rejected`, `conflict`, `retry`, or `cancelled`.

MODA does not export application logs, SQL spans, request or response bodies, headers, raw URLs, query strings, route values, exception messages, customer/order/payment identifiers, or campaign codes. Checkout stores only a validated W3C `traceparent` on each durable reservation command. A worker span links to that context; baggage and `tracestate` are not persisted.

## Dashboards and alerts

Useful initial panels are request duration/count by service, method, and response status; active HTTP requests; Checkout reservation work duration and result counts; and service readiness. Traces show the sanitized service-to-service HTTP graph and Checkout worker links.

Set numeric thresholds, routing, and an on-call owner after pilot traffic and support ownership are established. No threshold or owner is assumed in code.

| Signal | Candidate alert | Threshold | Owner |
| --- | --- | --- | --- |
| HTTP 5xx share by service | sustained increase from agreed baseline | TBD | TBD |
| HTTP request duration | sustained latency increase on customer-critical paths | TBD | TBD |
| Checkout reservation results | elevated `retry` or `rejected` rate and worker duration | TBD | TBD |
| Service readiness | unavailable past agreed recovery objective | TBD | TBD |

## Verification

CI runs `tests/telemetry-safety.sh`. It verifies default Compose has no exporter/collector, the opt-in collector has no published port, OTLP metrics reach it, persisted reservation trace context is valid, and synthetic URL/query/header/body/`tracestate` sentinels are absent from exported telemetry. The Checkout service tests verify extraction and a real loopback HTTP request with baggage and `tracestate` present. The Compose check creates a fresh synthetic checkout after the collector starts, then waits for each expected signal.
