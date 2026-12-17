#!/usr/bin/env bash
set -Eeuo pipefail
set +x

repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

database_services=(db inventory-db identity-db checkout-db payments-db fulfillment-db promotions-db engagement-db)
database_names=(moda inventory identity checkout payments fulfillment promotions engagement)
database_users=(moda inventory identity checkout payments fulfillment promotions engagement)
database_volumes=(postgres-data inventory-data identity-data checkout-data payments-data fulfillment-data promotions-data engagement-data)
application_services=(api inventory identity checkout payments fulfillment promotions engagement)

restore_services=()
restore_databases=()
probe_containers=()
probe_applications=()
probe_services=()
probe_databases=()
probe_schemas=()
cleanup_failed=0
stream_failure_stage=''
stream_failure_status=''

fail() {
  printf 'Backup/restore rehearsal failed for %s at %s.\n' "$1" "$2" >&2
  printf '::error title=Backup/restore rehearsal failed::Backup/restore rehearsal failed for %s at %s.\n' "$1" "$2" >&2
  exit 1
}

unexpected_shell_failure() {
  local original_status=$?
  trap - ERR
  printf '::error title=Backup/restore rehearsal failed::Unexpected shell command failure during the backup/restore rehearsal.\n' >&2
  exit "$original_status"
}

trap unexpected_shell_failure ERR

probe_container_has_run_identity() {
  local container_id="$1"
  local application="$2"
  local labels

  if ! labels="$(docker inspect --format '{{index .Config.Labels "com.docker.compose.project"}}|{{index .Config.Labels "com.docker.compose.service"}}|{{index .Config.Labels "com.moda.backup-restore.run"}}|{{index .Config.Labels "com.moda.backup-restore.application"}}' \
    "$container_id" 2>/dev/null)"; then
    return 1
  fi
  [[ "$labels" == "$COMPOSE_PROJECT_NAME|$application|$run_token|$application" ]]
}

docker_timestamp_to_epoch() {
  local timestamp="$1"
  local parsed

  if parsed="$(date -u -d "$timestamp" +%s 2>/dev/null)" && [[ "$parsed" =~ ^[0-9]+$ ]]; then
    printf '%s' "$parsed"
    return 0
  fi

  local whole_seconds="$timestamp"
  local date_format='%Y-%m-%dT%H:%M:%S'
  if [[ "$whole_seconds" =~ ^(.*)\.[0-9]+(Z|[+-][0-9]{2}:[0-9]{2})$ ]]; then
    whole_seconds="${BASH_REMATCH[1]}${BASH_REMATCH[2]}"
  fi
  if [[ "$whole_seconds" == *Z ]]; then
    whole_seconds="${whole_seconds%Z}"
  elif [[ "$whole_seconds" =~ ^(.*)([+-][0-9]{2}):([0-9]{2})$ ]]; then
    whole_seconds="${BASH_REMATCH[1]}${BASH_REMATCH[2]}${BASH_REMATCH[3]}"
    date_format='%Y-%m-%dT%H:%M:%S%z'
  fi
  if parsed="$(date -u -j -f "$date_format" "$whole_seconds" +%s 2>/dev/null)" &&
    [[ "$parsed" =~ ^[0-9]+$ ]]; then
    printf '%s' "$parsed"
    return 0
  fi
  return 1
}

verify_fresh_database_volume() {
  local service="$1"
  local logical_volume="$2"
  local expected_volume="${COMPOSE_PROJECT_NAME}_${logical_volume}"
  local container_id
  local container_labels
  local mounts
  local mount_count=0
  local mount_type
  local mount_name
  local mount_destination
  local volume_metadata
  local volume_name
  local volume_project
  local volume_key
  local volume_created_at
  local volume_created_epoch
  local earliest_allowed_epoch="$MODA_BACKUP_RESTORE_STARTED_AT_EPOCH"

  if ! container_id="$(docker compose ps -q "$service" 2>/dev/null)" ||
    [[ -z "$container_id" || "$container_id" == *$'\n'* ]]; then
    fail "$service" 'source database container identity'
  fi
  if ! container_labels="$(docker inspect --format '{{index .Config.Labels "com.docker.compose.project"}}|{{index .Config.Labels "com.docker.compose.service"}}' \
    "$container_id" 2>/dev/null)" ||
    [[ "$container_labels" != "$COMPOSE_PROJECT_NAME|$service" ]]; then
    fail "$service" 'source database Compose project identity'
  fi

  if ! mounts="$(docker inspect --format '{{range .Mounts}}{{.Type}}|{{.Name}}|{{.Destination}}{{println}}{{end}}' \
    "$container_id" 2>/dev/null)"; then
    fail "$service" 'source database volume inspection'
  fi
  while IFS='|' read -r mount_type mount_name mount_destination; do
    [[ -n "$mount_type" ]] || continue
    mount_count=$((mount_count + 1))
    if [[ "$mount_type" != 'volume' || "$mount_name" != "$expected_volume" ||
      "$mount_destination" != '/var/lib/postgresql/data' ]]; then
      fail "$service" 'source database must use only its expected named Compose volume'
    fi
  done <<< "$mounts"
  [[ "$mount_count" == '1' ]] || fail "$service" 'source database named volume mount'

  if ! volume_metadata="$(docker volume inspect --format '{{.Name}}|{{index .Labels "com.docker.compose.project"}}|{{index .Labels "com.docker.compose.volume"}}|{{.CreatedAt}}' \
    "$expected_volume" 2>/dev/null)"; then
    fail "$service" 'source database Compose volume identity'
  fi
  IFS='|' read -r volume_name volume_project volume_key volume_created_at <<< "$volume_metadata"
  if [[ "$volume_name" != "$expected_volume" ||
    "$volume_project" != "$COMPOSE_PROJECT_NAME" || "$volume_key" != "$logical_volume" ]]; then
    fail "$service" 'source database volume project labels'
  fi
  if ! volume_created_epoch="$(docker_timestamp_to_epoch "$volume_created_at")"; then
    fail "$service" 'source database volume creation timestamp'
  fi
  ((volume_created_epoch > earliest_allowed_epoch)) ||
    fail "$service" 'source database volume predates this fresh Compose run'
}

cleanup() {
  local original_status=$?
  local index
  local running_state
  local application
  local container_id
  trap - EXIT INT TERM HUP

  for ((index=${#probe_containers[@]} - 1; index >= 0; index--)); do
    container_id="${probe_containers[$index]}"
    application="${probe_applications[$index]}"
    if docker container inspect "$container_id" >/dev/null 2>&1; then
      if ! probe_container_has_run_identity "$container_id" "$application"; then
        cleanup_failed=1
        printf 'Skipping cleanup for a probe container without verified Compose and MODA ownership.\n' >&2
        continue
      fi
      if ! docker stop --time=10 "$container_id" >/dev/null 2>&1; then
        running_state="$(docker inspect --format '{{.State.Running}}' "$container_id" 2>/dev/null || true)"
        if [[ "$running_state" == 'true' ]]; then cleanup_failed=1; fi
      fi
      if ! docker rm "$container_id" >/dev/null 2>&1; then
        cleanup_failed=1
      fi
    fi
  done

  for ((index=${#restore_databases[@]} - 1; index >= 0; index--)); do
    if ! docker compose exec -T "${restore_services[$index]}" sh -ec '
      export PGPASSWORD="${POSTGRES_PASSWORD:?}"
      exec dropdb --if-exists --host=127.0.0.1 --username="$POSTGRES_USER" "$1"
    ' sh "${restore_databases[$index]}" >/dev/null 2>&1; then
      cleanup_failed=1
    fi
  done

  for ((index=${#probe_schemas[@]} - 1; index >= 0; index--)); do
    if ! docker compose exec -T "${probe_services[$index]}" sh -ec '
      export PGPASSWORD="${POSTGRES_PASSWORD:?}"
      psql --no-psqlrc --quiet --set=ON_ERROR_STOP=1 \
        --host=127.0.0.1 --username="$POSTGRES_USER" --dbname="$1" \
        --command="DROP SCHEMA IF EXISTS \"$2\" CASCADE" >/dev/null
    ' sh "${probe_databases[$index]}" "${probe_schemas[$index]}" >/dev/null 2>&1; then
      cleanup_failed=1
    fi
  done

  if ((cleanup_failed)); then
    printf 'Temporary restore resources could not all be removed. Inspect the isolated Development Compose databases.\n' >&2
    if ((original_status == 0)); then original_status=1; fi
  fi
  exit "$original_status"
}

probe_restored_application() {
  local application="$1"
  local database_service="$2"
  local database_owner="$3"
  local restore_database="$4"
  local database_password
  local connection_string
  local probe_name
  local container_id
  local container_ip
  local probe_base_url
  local restored_seed_sellers
  local published_address
  local probe_port
  local deadline
  local response
  local ready=0
  local running_state
  local probe_run_env

  if ! database_password="$(docker compose exec -T "$database_service" sh -ec \
    'printf "%s" "${POSTGRES_PASSWORD:?}"' 2>/dev/null)" ||
    [[ ! "$database_password" =~ ^[A-Za-z0-9._-]+$ ]]; then
    fail "$application" 'synthetic restore probe credential'
  fi

  connection_string="Host=${database_service};Database=${restore_database};Username=${database_owner};Password=${database_password}"
  probe_name="moda-restore-probe-${run_token}-${application}"
  if docker container inspect "$probe_name" >/dev/null 2>&1; then
    fail "$application" 'temporary application container name collision'
  fi
  probe_run_env=(--env ConnectionStrings__Store)

  if [[ "$application" == 'identity' ]]; then
    # Keep the temporary app's key ring inside its disposable container.
    probe_run_env+=(--env 'DataProtection__KeyPath=/tmp')
    if ! restored_seed_sellers="$(docker compose exec -T "$database_service" sh -ec '
      export PGPASSWORD="${POSTGRES_PASSWORD:?}"
      deniz_literal="$(printf "\\047%s\\047" "deniz")"
      kiyi_literal="$(printf "\\047%s\\047" "kiyi")"
      approved_literal="$(printf "\\047%s\\047" "Approved")"
      psql --no-psqlrc --quiet --tuples-only --no-align --set=ON_ERROR_STOP=1 \
        --host=127.0.0.1 --username="$POSTGRES_USER" --dbname="$1" \
        --command="SELECT count(*) FROM sellers WHERE \"Id\" IN (${deniz_literal},${kiyi_literal}) AND \"Status\"=${approved_literal}"
    ' sh "$restore_database" 2>/dev/null)"; then
      fail "$application" 'restored Identity seed-row preflight'
    fi
    [[ "$restored_seed_sellers" == '2' ]] || fail "$application" 'restored Identity seed-row preflight'
  fi

  if [[ "$application" == 'checkout' ]]; then
    # The restored copy can contain retryable reservation work. Keep its worker
    # from calling the live Inventory service while the read-only probe runs.
    probe_run_env+=(--env 'InventoryUrl=http://127.0.0.1:9/')
  fi

  if ! container_id="$(ConnectionStrings__Store="$connection_string" docker compose run \
    --no-deps --detach --name "$probe_name" \
    --label "com.moda.backup-restore.run=$run_token" \
    --label "com.moda.backup-restore.application=$application" \
    --publish '127.0.0.1::8080' "${probe_run_env[@]}" "$application" 2>/dev/null)" ||
    [[ -z "$container_id" ]]; then
    fail "$application" 'temporary restored-database application start'
  fi
  probe_containers+=("$container_id")
  probe_applications+=("$application")
  if ! probe_container_has_run_identity "$container_id" "$application"; then
    fail "$application" 'temporary application Compose and MODA run identity'
  fi

  if ! published_address="$(docker port "$container_id" 8080/tcp 2>/dev/null)"; then
    fail "$application" 'temporary application loopback port lookup'
  fi
  probe_port="${published_address##*:}"
  [[ "$probe_port" =~ ^[0-9]+$ ]] || fail "$application" 'temporary application loopback port lookup'

  deadline=$((SECONDS + 45))
  while ((SECONDS <= deadline)); do
    if { exec 3<>"/dev/tcp/127.0.0.1/$probe_port"; } 2>/dev/null; then
      if printf 'GET /ready HTTP/1.0\r\nHost: localhost\r\nConnection: close\r\n\r\n' >&3 2>/dev/null &&
        IFS= read -r -t 2 response <&3; then
        exec 3>&-
        if [[ "$response" == *' 200 '* ]]; then
          ready=1
          break
        fi
      else
        exec 3>&-
      fi
    fi
    sleep 1
  done
  ((ready)) || fail "$application" 'restored-database /ready probe'

  if ! container_ip="$(docker inspect --format '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' \
    "$container_id" 2>/dev/null)" ||
    [[ ! "$container_ip" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    fail "$application" 'temporary application Compose-network address lookup'
  fi
  probe_base_url="http://${container_ip}:8080"
  if ! docker compose run --rm --no-deps --entrypoint node catalog-test \
    backup-restore-reads.mjs "$application" "$probe_base_url"; then
    fail "$application" 'restored representative-record read'
  fi

  if ! probe_container_has_run_identity "$container_id" "$application"; then
    fail "$application" 'temporary application Compose and MODA run identity before cleanup'
  fi
  if ! docker stop --time=10 "$container_id" >/dev/null 2>&1; then
    running_state="$(docker inspect --format '{{.State.Running}}' "$container_id" 2>/dev/null || true)"
    [[ "$running_state" != 'true' ]] || fail "$application" 'temporary application graceful stop'
  fi
  docker rm "$container_id" >/dev/null 2>&1 || fail "$application" 'temporary application removal'
  printf 'Verified %s /ready and representative restored records.\n' "$application"
}

trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
trap 'exit 129' HUP

[[ "${MODA_BACKUP_RESTORE_CONFIRM_SYNTHETIC_ONLY:-}" == 'YES' ]] ||
  fail 'host' 'set MODA_BACKUP_RESTORE_CONFIRM_SYNTHETIC_ONLY=YES only for synthetic Development data'
[[ "${COMPOSE_PROJECT_NAME:-}" =~ ^moda-backup-restore-[a-z0-9][a-z0-9_-]{5,31}$ ]] ||
  fail 'host' 'use a unique COMPOSE_PROJECT_NAME beginning moda-backup-restore-'
[[ "${MODA_BACKUP_RESTORE_STARTED_AT_EPOCH:-}" =~ ^[1-9][0-9]{8,10}$ ]] ||
  fail 'host' 'set MODA_BACKUP_RESTORE_STARTED_AT_EPOCH before docker compose up'

command -v docker >/dev/null 2>&1 || fail 'host' 'Docker CLI unavailable'
docker compose version >/dev/null 2>&1 || fail 'host' 'Docker Compose unavailable'

if ! docker compose run --rm --no-deps --entrypoint node catalog-test \
  backup-restore-reads.mjs validate >/dev/null 2>&1; then
  fail 'catalog-test' 'synthetic restore fixture preflight; run the Compose journey suite first'
fi

run_token="$(date -u +%Y%m%d%H%M%S)_$$_${RANDOM}${RANDOM}"

# Refuse Staging or Production containers. This rehearsal restores full database
# copies and must use only disposable, synthetic Development data.
for service in "${application_services[@]}"; do
  if ! runtime_environment="$(docker compose exec -T "$service" sh -ec \
    'printf "%s|%s" "${ASPNETCORE_ENVIRONMENT:-}" "${DOTNET_ENVIRONMENT:-}"' 2>/dev/null)"; then
    fail "$service" 'Development environment preflight'
  fi
  if [[ "$runtime_environment" != 'Development|' &&
        "$runtime_environment" != '|Development' &&
        "$runtime_environment" != 'Development|Development' ]]; then
    fail "$service" 'Development-only safety check'
  fi
done

for index in "${!database_services[@]}"; do
  service="${database_services[$index]}"
  database="${database_names[$index]}"
  owner="${database_users[$index]}"
  verify_fresh_database_volume "$service" "${database_volumes[$index]}"
  if ! docker compose exec -T "$service" sh -ec '
    set -eu
    test "${POSTGRES_DB:-}" = "$1"
    test "${POSTGRES_USER:-}" = "$2"
    test -n "${POSTGRES_PASSWORD:-}"
    export PGPASSWORD="$POSTGRES_PASSWORD"
    command -v pg_dump >/dev/null
    command -v pg_restore >/dev/null
    command -v psql >/dev/null
    command -v createdb >/dev/null
    command -v dropdb >/dev/null
    psql --no-psqlrc --quiet --tuples-only --no-align --set=ON_ERROR_STOP=1 \
      --host=127.0.0.1 --username="$POSTGRES_USER" --dbname="$POSTGRES_DB" \
      --command="SELECT 1" >/dev/null
  ' sh "$database" "$owner" >/dev/null 2>&1; then
    fail "$service" 'database identity, tools, or connection preflight'
  fi
done

stream_pg_dump() {
  docker compose exec -i -T "$1" sh -ec '
    export PGPASSWORD="${POSTGRES_PASSWORD:?}"
    exec pg_dump --host=127.0.0.1 --username="$POSTGRES_USER" \
      --dbname="$POSTGRES_DB" --format=custom
  '
}

dump_and_restore() {
  local service="$1" restore_database="$2"
  local -a pipeline_status=()
  local output line restore_category=unclassified dump_status restore_status
  stream_failure_stage=''
  stream_failure_status=''

  # Listing uses a separate stream. Drain the remaining archive after the TOC.
  set +e
  stream_pg_dump "$service" |
    docker compose exec -i -T "$service" sh -ec '
      if pg_restore --list >/dev/null 2>&1; then
        cat >/dev/null
      else
        cat >/dev/null
        exit 1
      fi
    '
  pipeline_status=( "${PIPESTATUS[@]}" )
  set -e
  if (( pipeline_status[0] != 0 || pipeline_status[1] != 0 )); then
    stream_failure_stage='pg_restore-list'
    stream_failure_status="${pipeline_status[0]}-${pipeline_status[1]}"
    return 1
  fi

  set +e
  output="$(
    set +e
    stream_pg_dump "$service" |
      docker compose exec -i -T "$service" sh -ec '
        export PGPASSWORD="${POSTGRES_PASSWORD:?}"
        if diagnostics="$(pg_restore --host=127.0.0.1 --username="$POSTGRES_USER" \
          --dbname="$1" --no-owner --no-privileges --exit-on-error 2>&1 >/dev/null)"; then
          exit 0
        else
          restore_status=$?
        fi
        case "$diagnostics" in
          *"connection to server"*|*"could not connect"*|*"authentication failed"*) category=database-connect ;;
          *"input file"*|*"archive"*|*"end of file"*) category=archive-read ;;
          *"error:"*|*"ERROR:"*) category=object-restore ;;
          *) category=unclassified ;;
        esac
        printf "RESTORE_CATEGORY=%s\n" "$category"
        exit "$restore_status"
      ' sh "$restore_database"
    pipeline_status=( "${PIPESTATUS[@]}" )
    printf 'PIPELINE_STATUS=%s,%s\n' "${pipeline_status[0]}" "${pipeline_status[1]}"
  )"
  set -e
  dump_status=1
  restore_status=1
  while IFS= read -r line; do
    case "$line" in
      RESTORE_CATEGORY=archive-read|RESTORE_CATEGORY=database-connect|RESTORE_CATEGORY=object-restore|RESTORE_CATEGORY=unclassified)
        restore_category="${line#RESTORE_CATEGORY=}" ;;
      PIPELINE_STATUS=*)
        IFS=, read -r dump_status restore_status <<< "${line#PIPELINE_STATUS=}" ;;
    esac
  done <<< "$output"
  if (( dump_status != 0 && restore_status != 0 )); then
    stream_failure_stage="pg_dump-and-pg_restore-$restore_category"
    stream_failure_status="$dump_status-$restore_status"
    return 1
  elif (( dump_status != 0 )); then
    stream_failure_stage='pg_dump'
    stream_failure_status="$dump_status"
    return 1
  elif (( restore_status != 0 )); then
    stream_failure_stage="pg_restore-$restore_category"
    stream_failure_status="$restore_status"
    return 1
  fi
  return 0
}

for index in "${!database_services[@]}"; do
  service="${database_services[$index]}"
  database="${database_names[$index]}"
  restore_database="moda_restore_${run_token}_${database}"
  probe_schema="br_probe_${run_token}_${database}"
  marker="synthetic_${run_token}_${database}"

  [[ "$probe_schema" =~ ^[A-Za-z0-9_]+$ && "$marker" =~ ^[A-Za-z0-9_]+$ ]] ||
    fail "$service" 'synthetic marker identifier validation'

  if ! schema_exists="$(docker compose exec -T "$service" sh -ec '
    export PGPASSWORD="${POSTGRES_PASSWORD:?}"
    schema_name_literal="$(printf "\\047%s\\047" "$1")"
    exec psql --no-psqlrc --quiet --tuples-only --no-align --set=ON_ERROR_STOP=1 \
      --host=127.0.0.1 --username="$POSTGRES_USER" --dbname="$POSTGRES_DB" \
      --command="SELECT EXISTS (SELECT 1 FROM information_schema.schemata WHERE schema_name = ${schema_name_literal})"
  ' sh "$probe_schema" 2>/dev/null)"; then
    fail "$service" 'synthetic marker schema collision preflight'
  fi
  [[ "$schema_exists" == 'f' ]] || fail "$service" 'synthetic marker schema collision'

  if ! docker compose exec -T "$service" sh -ec '
    export PGPASSWORD="${POSTGRES_PASSWORD:?}"
    marker_sql=$(printf "BEGIN; CREATE SCHEMA \"%s\"; CREATE TABLE \"%s\".backup_restore_probe (marker text PRIMARY KEY); INSERT INTO \"%s\".backup_restore_probe (marker) VALUES (\047%s\047); COMMIT;" "$1" "$1" "$1" "$2")
    psql --no-psqlrc --quiet --set=ON_ERROR_STOP=1 \
      --host=127.0.0.1 --username="$POSTGRES_USER" --dbname="$POSTGRES_DB" \
      --command="$marker_sql" \
      >/dev/null
  ' sh "$probe_schema" "$marker" >/dev/null 2>&1; then
    fail "$service" 'synthetic marker creation'
  fi
  probe_services+=("$service")
  probe_databases+=("$database")
  probe_schemas+=("$probe_schema")

  if ! restore_database_exists="$(docker compose exec -T "$service" sh -ec '
    export PGPASSWORD="${POSTGRES_PASSWORD:?}"
    database_name_literal="$(printf "\\047%s\\047" "$1")"
    exec psql --no-psqlrc --quiet --tuples-only --no-align --set=ON_ERROR_STOP=1 \
      --host=127.0.0.1 --username="$POSTGRES_USER" --dbname="$POSTGRES_DB" \
      --command="SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = ${database_name_literal})"
  ' sh "$restore_database" 2>/dev/null)"; then
    fail "$service" 'restore database collision preflight'
  fi
  [[ "$restore_database_exists" == 'f' ]] || fail "$service" 'restore database name collision'

  if ! docker compose exec -T "$service" sh -ec '
    export PGPASSWORD="${POSTGRES_PASSWORD:?}"
    exec createdb --host=127.0.0.1 --username="$POSTGRES_USER" \
      --template=template0 "$1"
  ' sh "$restore_database" >/dev/null 2>&1; then
    fail "$service" 'isolated restore database creation'
  fi
  restore_services+=("$service")
  restore_databases+=("$restore_database")

  if ! dump_and_restore "$service" "$restore_database" >/dev/null 2>&1; then
    fail "$service" "stream ${stream_failure_stage} exit ${stream_failure_status}"
  fi

  if ! restored_marker="$(docker compose exec -T "$service" sh -ec '
    export PGPASSWORD="${POSTGRES_PASSWORD:?}"
    marker_sql=$(printf "SELECT count(*) = 1 FROM \"%s\".backup_restore_probe WHERE marker = \047%s\047" "$2" "$3")
    psql --no-psqlrc --quiet --tuples-only --no-align --set=ON_ERROR_STOP=1 \
      --host=127.0.0.1 --username="$POSTGRES_USER" \
      --dbname="$1" \
      --command="$marker_sql"
  ' sh "$restore_database" "$probe_schema" "$marker" 2>/dev/null)"; then
    fail "$service" 'restored marker query'
  fi
  [[ "$restored_marker" == 't' ]] || fail "$service" 'restored marker verification'

  printf 'Verified dump and restore for %s.\n' "$database"
  owner="${database_users[$index]}"
  probe_restored_application "${application_services[$index]}" "$service" "$owner" "$restore_database"
done

printf 'All eight synthetic Development database restore, readiness, and representative-record checks passed. No dump files were written.\n'
