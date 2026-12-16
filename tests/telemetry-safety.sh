#!/usr/bin/env bash
set -euo pipefail

base_compose=(docker compose -f compose.yaml)
default_config="$("${base_compose[@]}" config --format json)"
printf '%s' "$default_config" | node -e '
let source = "";
process.stdin.setEncoding("utf8");
process.stdin.on("data", chunk => source += chunk);
process.stdin.on("end", () => {
  const services = JSON.parse(source).services || {};
  if (services["otel-collector"]) process.exit(1);
  for (const [name, service] of Object.entries(services)) {
    const environment = service.environment || {};
    if (Object.keys(environment).some(key => key.startsWith("OTEL_") || key.startsWith("MODA_TELEMETRY_"))) {
      process.stderr.write("Default Compose unexpectedly enables telemetry for " + name + ".\n");
      process.exit(1);
    }
  }
});
'

export OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4317
export OTEL_EXPORTER_OTLP_PROTOCOL=grpc
export OTEL_BSP_SCHEDULE_DELAY=1000
export OTEL_METRIC_EXPORT_INTERVAL=1000
export MODA_TELEMETRY_TRACE_RATIO=1
telemetry_compose=(docker compose -f compose.yaml -f compose.telemetry.yaml --profile telemetry)
telemetry_config="$("${telemetry_compose[@]}" config --format json)"
printf '%s' "$telemetry_config" | node -e '
let source = "";
process.stdin.setEncoding("utf8");
process.stdin.on("data", chunk => source += chunk);
process.stdin.on("end", () => {
  const services = JSON.parse(source).services || {};
  for (const name of ["api", "identity", "inventory", "checkout", "payments", "fulfillment", "promotions"]) {
    if (services[name]?.environment?.OTEL_EXPORTER_OTLP_ENDPOINT !== "http://otel-collector:4317") {
      process.stderr.write("Telemetry endpoint missing for " + name + ".\n");
      process.exit(1);
    }
  }
  if (!services["otel-collector"] || (services["otel-collector"].ports || []).length) {
    process.stderr.write("The opt-in collector must stay private to the Compose network.\n");
    process.exit(1);
  }
});
'

collector_log="$(mktemp)"
cleanup() {
  rm -f "$collector_log"
  "${telemetry_compose[@]}" down --remove-orphans >/dev/null 2>&1 || true
  "${base_compose[@]}" up -d --wait --wait-timeout 180 >/dev/null 2>&1 || true
}
trap cleanup EXIT
"${telemetry_compose[@]}" up -d --wait --wait-timeout 180

path_sentinel=moda-private-path-telemetry-sentinel
email_sentinel=person-telemetry@example.invalid
payment_sentinel=payment_identifier_telemetry_sentinel
campaign_sentinel=campaign_code_telemetry_sentinel
tracestate_sentinel=tracestate_private_telemetry_sentinel
header_sentinel=header_token_telemetry_sentinel
body_sentinel=body_reset_link_telemetry_sentinel

status="$(curl --silent --show-error --output /dev/null --write-out '%{http_code}' \
  --request GET \
  --header "X-Moda-Telemetry-Privacy-Test: $header_sentinel" \
  --header "traceparent: 00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01" \
  --header "tracestate: moda=$tracestate_sentinel" \
  --data-binary "$body_sentinel" \
  "http://127.0.0.1:5080/api/catalog/products/$path_sentinel?email=$email_sentinel&paymentId=$payment_sentinel&campaignCode=$campaign_sentinel")"
if [ "$status" != "404" ]; then
  printf 'Telemetry privacy probe returned unexpected status %s.\n' "$status" >&2
  exit 1
fi

# Create a fresh product and reservation after the collector starts.
probe_slug="telemetry-${RANDOM}-${RANDOM}"
"${telemetry_compose[@]}" run --rm -e MODA_TEST_SLUG="$probe_slug" --entrypoint node catalog-test journey.mjs telemetry-fixture
if ! probe_output="$("${telemetry_compose[@]}" run --rm -e MODA_TEST_SLUG="$probe_slug" -e MODA_TELEMETRY_WORKER_PROBE=1 --entrypoint node catalog-test checkout.mjs)"; then
  printf 'Synthetic telemetry checkout failed.\n' >&2
  exit 1
fi
probe_order_id="$(printf '%s\n' "$probe_output" | sed -n 's/^TELEMETRY_ORDER_ID=//p')"
if ! [[ "$probe_order_id" =~ ^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$ ]]; then
  printf 'Synthetic telemetry checkout did not return one order ID.\n' >&2
  exit 1
fi

traceparents="$("${telemetry_compose[@]}" exec -T checkout-db psql -U checkout -d checkout -Atc \
  "SELECT count(*) FROM reservation_commands WHERE order_id = '$probe_order_id' AND traceparent ~ '^00-[0-9a-f]{32}-[0-9a-f]{16}-[0-9a-f]{2}$'")"
if ! [[ "$traceparents" =~ ^[1-9][0-9]*$ ]]; then
  printf 'No valid W3C traceparent was found on the synthetic reservation command.\n' >&2
  exit 1
fi

signals=('moda-api' 'http.server.request.duration' 'HTTP server request' \
  'moda.checkout.reservation.work.count' 'moda.checkout.reservation.work.duration' 'Background work')
for attempt in {1..30}; do
  "${telemetry_compose[@]}" logs --no-color otel-collector > "$collector_log"
  missing=()
  for signal in "${signals[@]}"; do
    if ! grep -Fq "$signal" "$collector_log"; then missing+=("$signal"); fi
  done
  if ((${#missing[@]} == 0)); then break; fi
  sleep 1
done
if ((${#missing[@]} != 0)); then
  printf 'Collector did not receive expected signal %s after 30 seconds.\n' "${missing[@]}" >&2
  exit 1
fi
for sentinel in "$path_sentinel" "$email_sentinel" "$payment_sentinel" "$campaign_sentinel" "$tracestate_sentinel" "$header_sentinel" "$body_sentinel"; do
  if grep -Fq "$sentinel" "$collector_log"; then
    printf 'Telemetry export included a synthetic privacy sentinel.\n' >&2
    exit 1
  fi
done
printf 'Opt-in OTLP telemetry exported; default Compose stayed off and privacy sentinels were absent.\n'
")"
if ! [[ "$traceparents" =~ ^[1-9][0-9]*$ ]]; then
  printf 'No valid W3C traceparent was found on a persisted reservation command.\n' >&2
  exit 1
fi

signals=('moda-api' 'http.server.request.duration' 'HTTP server request' \
  'moda.checkout.reservation.work.count' 'moda.checkout.reservation.work.duration' 'Background work')
for attempt in {1..30}; do
  "${telemetry_compose[@]}" logs --no-color otel-collector > "$collector_log"
  missing=()
  for signal in "${signals[@]}"; do
    if ! grep -Fq "$signal" "$collector_log"; then missing+=("$signal"); fi
  done
  if ((${#missing[@]} == 0)); then break; fi
  sleep 1
done
if ((${#missing[@]} != 0)); then
  printf 'Collector did not receive expected signal %s after 30 seconds.\n' "${missing[@]}" >&2
  exit 1
fi
for sentinel in "$path_sentinel" "$email_sentinel" "$payment_sentinel" "$campaign_sentinel" "$tracestate_sentinel" "$header_sentinel" "$body_sentinel"; do
  if grep -Fq "$sentinel" "$collector_log"; then
    printf 'Telemetry export included a synthetic privacy sentinel.\n' >&2
    exit 1
  fi
done
printf 'Opt-in OTLP telemetry exported; default Compose stayed off and privacy sentinels were absent.\n'
