#!/usr/bin/env bash
set -euo pipefail
export LC_ALL=C

if [[ "$#" -lt 1 ]]; then
  echo "Pass the isolated Staging docker compose command as arguments." >&2
  exit 2
fi

compose=("$@")
project_name=""
for ((index = 0; index < ${#compose[@]}; index++)); do
  if [[ "${compose[$index]}" == "--project-name" || "${compose[$index]}" == "-p" ]]; then
    next_index=$((index + 1))
    project_name="${compose[$next_index]:-}"
    break
  fi
done
if [[ "$project_name" != "moda-staging-hardening" ]]; then
  echo "Refusing migration acceptance outside Compose project moda-staging-hardening." >&2
  exit 2
fi

repo_root="$(git rev-parse --show-toplevel)"
cd "$repo_root"
base_sha="${MODA_MIGRATIONS_BASE_SHA:-}"
if [[ -z "$base_sha" || "$base_sha" =~ ^0+$ ]]; then
  echo "MODA_MIGRATIONS_BASE_SHA must name the pull-request base or push event's before commit." >&2
  exit 2
fi
if ! git cat-file -e "$base_sha^{commit}" 2>/dev/null; then
  echo "Migration base commit $base_sha is not available; check out full history before running this suite." >&2
  exit 2
fi
if [[ ! "$base_sha" =~ ^[0-9a-f]{40,64}$ ]]; then
  echo "MODA_MIGRATIONS_BASE_SHA is not a full commit SHA." >&2
  exit 2
fi

services=(api checkout engagement fulfillment identity inventory payments promotions)
declare -A db_service=(
  [api]=db [checkout]=checkout-db [fulfillment]=fulfillment-db
  [identity]=identity-db [inventory]=inventory-db [payments]=payments-db
  [engagement]=engagement-db [promotions]=promotions-db
)
declare -A db_name=(
  [api]=moda [checkout]=checkout [fulfillment]=fulfillment
  [identity]=identity [inventory]=inventory [payments]=payments
  [engagement]=engagement [promotions]=promotions
)
declare -A db_user=(
  [api]=moda [checkout]=checkout [fulfillment]=fulfillment
  [identity]=identity [inventory]=inventory [payments]=payments
  [engagement]=engagement [promotions]=promotions
)
declare -A password_variable=(
  [api]=POSTGRES_PASSWORD [checkout]=CHECKOUT_PASSWORD [fulfillment]=FULFILLMENT_PASSWORD
  [identity]=IDENTITY_PASSWORD [inventory]=INVENTORY_PASSWORD [payments]=PAYMENTS_PASSWORD
  [engagement]=ENGAGEMENT_PASSWORD [promotions]=PROMOTIONS_PASSWORD
)
declare -A migration_path=(
  [api]=backend/Moda.Api/Migrations
  [checkout]=backend/Moda.Checkout/Migrations
  [fulfillment]=backend/Moda.Fulfillment/Migrations
  [identity]=backend/Moda.Identity/Migrations
  [inventory]=backend/Moda.Inventory/Migrations
  [payments]=backend/Moda.Payments/Migrations
  [engagement]=backend/Moda.Engagement/Migrations
  [promotions]=backend/Moda.Promotions/Migrations
)
declare -A history_table=(
  [api]=schema_versions [checkout]=checkout_schema_versions
  [fulfillment]=fulfillment_schema_versions [identity]=identity_schema_versions
  [inventory]=schema_versions [payments]=payments_schema_versions
  [engagement]=schema_versions [promotions]=schema_versions
)
declare -A current_files
declare -A base_files
declare -A current_manifest
declare -A base_manifest

scratch_dir="$(mktemp -d "${RUNNER_TEMP:-/tmp}/moda-migrations.XXXXXX")"
nonce="${GITHUB_RUN_ID:-local}_${BASHPID}_${RANDOM}"
temp_databases=()
containers=()
created_database=""

cleanup() {
  local exit_code=$?
  trap - EXIT INT TERM HUP
  for container_name in "${containers[@]}"; do
    if docker container inspect "$container_name" >/dev/null 2>&1; then
      local labels
      labels="$(docker inspect --format '{{index .Config.Labels "com.docker.compose.project"}}|{{index .Config.Labels "com.moda.migrations.run"}}' "$container_name" 2>/dev/null || true)"
      if [[ "$labels" == "$project_name|$nonce" ]]; then
        docker rm -f "$container_name" >/dev/null 2>&1 || true
      else
        echo "Skipping cleanup of a migration container without verified run ownership." >&2
      fi
    fi
  done
  for database_entry in "${temp_databases[@]}"; do
    IFS='|' read -r db_container db_owner database_name <<< "$database_entry"
    "${compose[@]}" exec -T "$db_container" psql -X -q -U "$db_owner" -d postgres \
      -v ON_ERROR_STOP=1 -c "DROP DATABASE IF EXISTS \"$database_name\" WITH (FORCE)" \
      >/dev/null 2>&1 || true
  done
  rm -rf "$scratch_dir"
  exit "$exit_code"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
trap 'exit 129' HUP

echo "Checking immutable base migration files and materializing the exact base SQL set."
migration_delta=0
for service in "${services[@]}"; do
  path="${migration_path[$service]}"
  current_list="$scratch_dir/$service.current-paths"
  base_list="$scratch_dir/$service.base-paths"
  current_manifest[$service]="$scratch_dir/$service.current-manifest"
  base_manifest[$service]="$scratch_dir/$service.base-manifest"
  snapshot_directory="$scratch_dir/$service-base"
  mkdir -p "$snapshot_directory"
  current_files[$service]=""
  base_files[$service]=""
  : > "${current_manifest[$service]}"
  : > "${base_manifest[$service]}"

  git ls-tree -r --name-only HEAD -- "$path" > "$current_list"
  git ls-tree -r --name-only "$base_sha" -- "$path" > "$base_list"

  while IFS= read -r file_path; do
    [[ "$file_path" == *.sql ]] || continue
    filename="${file_path##*/}"
    current_blob="$(git rev-parse "HEAD:$file_path")"
    printf '%s %s\n' "$filename" "$current_blob" >> "${current_manifest[$service]}"
    current_files[$service]+="$filename"$'\n'
  done < "$current_list"

  while IFS= read -r file_path; do
    [[ "$file_path" == *.sql ]] || continue
    filename="${file_path##*/}"
    base_blob="$(git rev-parse "$base_sha:$file_path")"
    current_blob="$(git rev-parse "HEAD:$path/$filename" 2>/dev/null || true)"
    if [[ -z "$current_blob" ]]; then
      echo "Existing base migration was deleted or renamed: $file_path. Add a new migration instead." >&2
      exit 1
    fi
    if [[ "$current_blob" != "$base_blob" ]]; then
      echo "Existing base migration was modified: $file_path. Migration SQL is immutable; add a new migration instead." >&2
      exit 1
    fi
    git show "$base_sha:$file_path" > "$snapshot_directory/$filename"
    printf '%s %s\n' "$filename" "$base_blob" >> "${base_manifest[$service]}"
    base_files[$service]+="$filename"$'\n'
  done < "$base_list"

  sort -o "${current_manifest[$service]}" "${current_manifest[$service]}"
  sort -o "${base_manifest[$service]}" "${base_manifest[$service]}"
  if [[ ! -s "${current_manifest[$service]}" ]]; then
    echo "No packaged SQL migrations are tracked for $service ($path)." >&2
    exit 1
  fi
  if ! cmp -s "${base_manifest[$service]}" "${current_manifest[$service]}"; then
    migration_delta=1
  fi

  current_files[$service]="$(printf '%s' "${current_files[$service]}" | sort -u)"
  base_files[$service]="$(printf '%s' "${base_files[$service]}" | sort -u)"
  printf '%s\n' "${current_files[$service]}" > "$scratch_dir/$service.current-history"
  printf '%s\n' "${base_files[$service]}" > "$scratch_dir/$service.base-history"
done

if [[ "$migration_delta" -eq 0 ]]; then
  echo "No SQL migration filename or content differs from base; the exact-base upgrade run verifies idempotency, not a simulated prior release."
else
  echo "The exact base SQL set is a genuine upgrade starting point; only additive migration files are permitted."
fi

declare -a database_services=(db inventory-db identity-db checkout-db payments-db fulfillment-db promotions-db engagement-db)
echo "Starting only the eight isolated Staging PostgreSQL services."
"${compose[@]}" up -d --wait --wait-timeout 120 "${database_services[@]}"

echo "Building the eight current packaged service images."
"${compose[@]}" build "${services[@]}"

create_temp_database() {
  local service="$1"
  local phase="$2"
  local container="${db_service[$service]}"
  local owner="${db_user[$service]}"
  local name="mig_${nonce}_${service}_${phase}"
  "${compose[@]}" exec -T "$container" psql -X -q -U "$owner" -d postgres \
    -v ON_ERROR_STOP=1 -c "CREATE DATABASE \"$name\"" >/dev/null
  temp_databases+=("$container|$owner|$name")
  created_database="$name"
}

register_container() {
  local name="$1"
  if docker container inspect "$name" >/dev/null 2>&1; then
    echo "Refusing to reuse an existing migration container name." >&2
    return 1
  fi
  containers+=("$name")
}

drop_temp_database() {
  local service="$1"
  local name="$2"
  "${compose[@]}" exec -T "${db_service[$service]}" psql -X -q -U "${db_user[$service]}" -d postgres \
    -v ON_ERROR_STOP=1 -c "DROP DATABASE IF EXISTS \"$name\" WITH (FORCE)" >/dev/null
  local index entry="${db_service[$service]}|${db_user[$service]}|$name"
  for index in "${!temp_databases[@]}"; do
    if [[ "${temp_databases[$index]}" == "$entry" ]]; then
      unset 'temp_databases[index]'
      break
    fi
  done
}

database_connection() {
  local service="$1"
  local name="$2"
  local variable="${password_variable[$service]}"
  local password="${!variable:-}"
  if [[ -z "$password" ]]; then
    echo "Required isolated Staging database password variable $variable is empty." >&2
    return 1
  fi
  printf 'Host=%s;Database=%s;Username=%s;Password=%s' \
    "${db_service[$service]}" "$name" "${db_user[$service]}" "$password"
}

run_migrator() {
  local service="$1"
  local name="$2"
  local phase="$3"
  local snapshot_directory="${4:-}"
  local container_name="$project_name-mg-$nonce-$service-$phase"
  local connection
  connection="$(database_connection "$service" "$name")"
  register_container "$container_name"
  local -a command=("${compose[@]}" run --rm --no-deps -T --name "$container_name" --label "com.moda.migrations.run=$nonce")
  if [[ -n "$snapshot_directory" ]]; then
    command+=(--volume "$snapshot_directory:/app/Migrations:ro")
  fi
  command+=(-e "ConnectionStrings__Store=$connection")
  timeout --signal=TERM --kill-after=10s 180s "${command[@]}" "$service" --migrate
}

assert_exact_history() {
  local service="$1"
  local name="$2"
  local expected_file="$3"
  local actual
  local expected
  actual="$("${compose[@]}" exec -T "${db_service[$service]}" psql -X -q -At -U "${db_user[$service]}" \
    -d "$name" -v ON_ERROR_STOP=1 -c "SELECT file FROM public.${history_table[$service]} ORDER BY file COLLATE \"C\"")"
  expected="$(cat "$expected_file")"
  if [[ "$actual" != "$expected" ]]; then
    echo "Migration history mismatch for $service database $name." >&2
    echo "Expected:" >&2
    cat "$expected_file" >&2
    echo "Actual:" >&2
    printf '%s\n' "$actual" >&2
    return 1
  fi
}

assert_normal_startup_fails_closed() {
  local service="$1"
  local name="$2"
  local container_name="$project_name-mg-$nonce-$service-guard"
  local log_file="$scratch_dir/$service.guard.log"
  local connection
  local expected
  local status
  local history_present
  local relation_count
  connection="$(database_connection "$service" "$name")"
  expected="Migration history table '${history_table[$service]}' is missing. Run this service with --migrate before starting it in Staging or Production."
  register_container "$container_name"
  if timeout --signal=TERM --kill-after=10s 90s "${compose[@]}" run --rm --no-deps -T --name "$container_name" --label "com.moda.migrations.run=$nonce" \
    -e "ConnectionStrings__Store=$connection" "$service" >"$log_file" 2>&1; then
    status=0
  else
    status=$?
  fi
  if [[ "$status" -eq 0 || "$status" -eq 124 || "$status" -eq 137 || "$status" -eq 143 ]]; then
    echo "Normal Staging startup did not fail promptly for $service (exit $status)." >&2
    tail -n 25 "$log_file" >&2 || true
    return 1
  fi
  if ! grep -Fq "$expected" "$log_file"; then
    echo "Normal Staging startup failed without the exact history-table error for $service (exit $status)." >&2
    tail -n 25 "$log_file" >&2 || true
    return 1
  fi
  history_present="$("${compose[@]}" exec -T "${db_service[$service]}" psql -X -q -At -U "${db_user[$service]}" \
    -d "$name" -v ON_ERROR_STOP=1 -c "SELECT to_regclass('public.${history_table[$service]}') IS NOT NULL")"
  relation_count="$("${compose[@]}" exec -T "${db_service[$service]}" psql -X -q -At -U "${db_user[$service]}" \
    -d "$name" -v ON_ERROR_STOP=1 -c "SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname !~ '^pg_toast' AND c.relkind <> 't'")"
  if [[ "$history_present" != "f" || "$relation_count" != "0" ]]; then
    echo "Normal Staging startup created database relations for $service (history_present=$history_present, relations=$relation_count)." >&2
    return 1
  fi
  echo "$service rejected normal Staging startup with the expected missing-history error and no database relations."
}

database_relation_signature() {
  local service="$1"
  local name="$2"
  "${compose[@]}" exec -T "${db_service[$service]}" psql -X -q -At -U "${db_user[$service]}" \
    -d "$name" -v ON_ERROR_STOP=1 -c "SELECT COALESCE(string_agg(n.nspname || '.' || c.relname || ':' || c.relkind::text, chr(10) ORDER BY n.nspname, c.relname), '') FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname !~ '^pg_toast' AND c.relkind <> 't'"
}

assert_unknown_history_fails_closed() {
  local service="$1"
  local name="$2"
  local container_name="$project_name-mg-$nonce-$service-unknown-guard"
  local log_file="$scratch_dir/$service.unknown-history.log"
  local sentinel="__unknown_ci_stale_migration__.sql"
  local connection
  local expected_error
  local expected_history
  local actual_history
  local before_relations
  local after_relations
  local status
  connection="$(database_connection "$service" "$name")"
  expected_error="Unexpected: $sentinel."
  before_relations="$(database_relation_signature "$service" "$name")"
  "${compose[@]}" exec -T "${db_service[$service]}" psql -X -q -U "${db_user[$service]}" \
    -d "$name" -v ON_ERROR_STOP=1 -c "INSERT INTO public.${history_table[$service]} (file) VALUES ('$sentinel')" >/dev/null
  expected_history="$(cat "$scratch_dir/$service.current-history")"
  expected_history="$(printf '%s\n%s\n' "$expected_history" "$sentinel" | sort)"
  register_container "$container_name"
  if timeout --signal=TERM --kill-after=10s 90s "${compose[@]}" run --rm --no-deps -T --name "$container_name" --label "com.moda.migrations.run=$nonce" \
    -e "ConnectionStrings__Store=$connection" "$service" >"$log_file" 2>&1; then
    status=0
  else
    status=$?
  fi
  if [[ "$status" -eq 0 || "$status" -eq 124 || "$status" -eq 137 || "$status" -eq 143 ]]; then
    echo "Normal Staging startup did not reject stale migration history for $service (exit $status)." >&2
    tail -n 25 "$log_file" >&2 || true
    return 1
  fi
  if ! grep -Fq "$expected_error" "$log_file"; then
    echo "Normal Staging startup failed without the exact stale-history error for $service (exit $status)." >&2
    tail -n 25 "$log_file" >&2 || true
    return 1
  fi
  actual_history="$("${compose[@]}" exec -T "${db_service[$service]}" psql -X -q -At -U "${db_user[$service]}" \
    -d "$name" -v ON_ERROR_STOP=1 -c "SELECT file FROM public.${history_table[$service]} ORDER BY file COLLATE \"C\"")"
  if [[ "$actual_history" != "$expected_history" ]]; then
    echo "Stale-history guard changed the recorded history for $service." >&2
    return 1
  fi
  after_relations="$(database_relation_signature "$service" "$name")"
  if [[ "$before_relations" != "$after_relations" ]]; then
    echo "Stale-history guard changed database relations for $service." >&2
    return 1
  fi
  echo "$service rejected an unknown history filename without changing recorded history or relations."
}

echo "Checking fail-closed Staging startup, clean installs, unknown history, and exact-base SQL upgrades."
for service in "${services[@]}"; do
  create_temp_database "$service" guard
  guard_db="$created_database"
  assert_normal_startup_fails_closed "$service" "$guard_db"
  drop_temp_database "$service" "$guard_db"

  create_temp_database "$service" clean
  clean_db="$created_database"
  run_migrator "$service" "$clean_db" clean
  assert_exact_history "$service" "$clean_db" "$scratch_dir/$service.current-history"
  assert_unknown_history_fails_closed "$service" "$clean_db"
  drop_temp_database "$service" "$clean_db"

  create_temp_database "$service" upgrade
  upgrade_db="$created_database"
  snapshot_directory="$scratch_dir/$service-base"
  run_migrator "$service" "$upgrade_db" base "$snapshot_directory"
  assert_exact_history "$service" "$upgrade_db" "$scratch_dir/$service.base-history"
  run_migrator "$service" "$upgrade_db" current
  assert_exact_history "$service" "$upgrade_db" "$scratch_dir/$service.current-history"
  drop_temp_database "$service" "$upgrade_db"
done

echo "Applying current packaged migrations to each isolated Staging database before application startup."
for service in "${services[@]}"; do
  run_migrator "$service" "${db_name[$service]}" staging
  assert_exact_history "$service" "${db_name[$service]}" "$scratch_dir/$service.current-history"
done
echo "All eight Staging databases now have the exact packaged migration history; application services may start."
