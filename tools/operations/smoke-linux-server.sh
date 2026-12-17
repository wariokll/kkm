#!/usr/bin/env bash
# Start a verified, unpacked Linux package (or an explicit framework-dependent server DLL); never install it.
set -euo pipefail
umask 077
ulimit -c 0

fail() { printf 'Linux server smoke: %s\n' "$*" >&2; exit 1; }
(( $# >= 1 && $# <= 3 )) || fail 'usage: smoke-linux-server.sh PATH/TO/Retail.Server[.dll] [TOUCH_TEST_DLL [sale|return]]'
[[ "$(uname -s)" == Linux ]] || fail 'Linux is required'
(( EUID != 0 )) || fail 'run as an unprivileged user, not root'
server=$(realpath -e -- "$1") || fail 'server executable not found'
serverdir=${server%/*}
launch=("$server")
smoke_label='packaged Linux server'
runtime_env=()
if [[ ${server##*/} == Retail.Server.dll ]]; then
    dotnet_bin=$(command -v dotnet) || fail '.NET 10 is required for a framework-dependent server'
    launch=("$(realpath -e -- "$dotnet_bin")" "$server")
    smoke_label='framework-dependent Linux server'
    runtime_env=(DOTNET_ROOT="${DOTNET_ROOT:-}")
    members=(Retail.Server.dll Retail.Server.runtimeconfig.json Retail.Server.deps.json)
else
    [[ ${server##*/} == Retail.Server && -f "$server" && -x "$server" ]] ||
        fail 'expected the unpacked Retail.Server executable or Retail.Server.dll'
    members=(Retail.Server.dll Retail.Server.runtimeconfig.json Retail.Server.deps.json libhostfxr.so libcoreclr.so)
fi
for member in "${members[@]}"; do
    [[ -s "$serverdir/$member" ]] || fail "missing server artifact: $member"
done

find_tool() {
    local tool=$1 candidate
    if [[ -n ${PG_BIN:-} ]]; then
        candidate="$PG_BIN/$tool"
    else
        candidate=$(command -v "$tool") || return 1
    fi
    [[ -f "$candidate" && -x "$candidate" ]] || return 1
    realpath -e -- "$candidate"
}
for tool in initdb pg_ctl psql; do
    path=$(find_tool "$tool") || fail "missing PostgreSQL 17 tool: $tool (set PG_BIN or PATH)"
    version=$("$path" --version) || fail "cannot read $tool version"
    case $version in
        "$tool (PostgreSQL) 17."*) ;;
        *) fail "PostgreSQL 17 required for $tool" ;;
    esac
    printf -v "$tool" '%s' "$path"
done
curl_bin=$(command -v curl) || fail 'curl with HTTP/2 support is required'
curl_version=$(LC_ALL=C "$curl_bin" -q --version) || fail 'cannot read curl capabilities'
grep -Eq '^Features: .*\bHTTP2\b' <<<"$curl_version" || fail 'curl with HTTP/2 support is required'
python_bin=$(command -v python3) || fail 'Python 3 is required'
touch_tests=
if (( $# >= 2 )); then
    case "${3:-sale}" in
        sale)
            touch_case=CompactCashSaleFromPinToSingleFiscalReceiptAndStockMovement
            touch_evidence='PIN, one fiscal receipt, one stock deduction'
            ;;
        return)
            touch_case=CompactCashReturnRequiresManagerPinAndRestoresSingleStockUnit
            touch_evidence='separate manager PIN, one fiscal refund, one stock unit restored'
            ;;
        *) fail 'touch scenario must be sale or return' ;;
    esac
    touch_tests=$(realpath -e -- "$2") || fail 'touch test assembly not found'
    [[ -s "$touch_tests" && ${touch_tests##*/} == Retail.Register.Desktop.Tests.dll ]] ||
        fail 'expected Retail.Register.Desktop.Tests.dll built with RegisterPinLive=true'
    dotnet_bin=$(command -v dotnet) || fail '.NET 10 SDK is required for the optional headless test'
fi

work=$(mktemp -d -- "${TMPDIR:-/tmp}/retail-server-smoke.XXXXXXXX")
server_pid=
clean_env() { env -i HOME="$work" TMPDIR="$work" PATH=/usr/bin:/bin LC_ALL=C "$@"; }
pg() { clean_env "$pg_ctl" -D "$work/pg" "$@"; }
pg_stop() { pg -m fast -w -t 15 stop >/dev/null 2>&1; }

wait_server() {
    local tick
    for ((tick=0; tick<$1; tick++)); do
        kill -0 "$server_pid" 2>/dev/null || return 0
        sleep 0.1
    done
    ! kill -0 "$server_pid" 2>/dev/null
}

cleanup() {
    local rc=$?
    trap - EXIT
    trap '' INT TERM
    if [[ -n "$server_pid" ]]; then
        if kill -TERM "$server_pid" 2>/dev/null && ! wait_server 30; then
            kill -KILL "$server_pid" 2>/dev/null || true
        fi
        wait "$server_pid" 2>/dev/null || true
    fi
    if [[ -f "$work/pg/postmaster.pid" ]] && ! pg_stop; then
        if ! pg -m immediate -w -t 10 stop >/dev/null 2>&1; then
            # Do not delete the live data directory if PostgreSQL could not be stopped.
            printf 'Linux server smoke: cannot stop isolated PostgreSQL; temporary files retained at %s\n' "$work" >&2
            exit 1
        fi
    fi
    if ! rm -rf -- "$work" || [[ -e "$work" ]]; then
        printf 'Linux server smoke: could not remove private fixture\n' >&2
        exit 1
    fi
    exit "$rc"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
work=$(realpath -e -- "$work")
mkdir -- "$work/home"
configuration=$(clean_env "$python_bin" - <<'PY'
import secrets
import socket
with socket.socket() as db, socket.socket() as app:
    db.bind(("127.0.0.1", 0))
    app.bind(("127.0.0.1", 0))
    print(db.getsockname()[1], app.getsockname()[1], *(secrets.token_hex(32) for _ in range(4)))
PY
)
read -r dbport serverport bootstrap_password db_password admin_password pin_pepper <<<"$configuration"
unset configuration
printf '%s\n' "$bootstrap_password" >"$work/pgpass"
clean_env timeout 35s "$initdb" -D "$work/pg" -U smoke_bootstrap --auth=scram-sha-256 \
    --pwfile="$work/pgpass" --locale=C --encoding=UTF8 >"$work/pg-init.log" 2>&1 ||
    fail 'cannot initialize disposable PostgreSQL 17'
rm -- "$work/pgpass"
pg_start() {
    pg -l "$work/pg.log" -o "-h 127.0.0.1 -c unix_socket_directories='' -p $dbport -c shared_buffers=64MB -c jit=off" \
        -w -t 20 start >/dev/null 2>&1
}
pg_start || fail 'cannot start disposable PostgreSQL on loopback'

database_sql() {
    local role=$1 password=$2 db=$3
    shift 3
    clean_env PGPASSWORD="$password" PGCONNECT_TIMEOUT=3 SMOKE_DB_PASSWORD="$db_password" \
        timeout 10s "$psql" --no-psqlrc --no-password --quiet --tuples-only --no-align \
        --set=ON_ERROR_STOP=1 -h 127.0.0.1 -p "$dbport" -U "$role" -d "$db" "$@"
}
bootstrap_sql() { database_sql smoke_bootstrap "$bootstrap_password" "$@"; }
app_sql() { database_sql retail_smoke_app "$db_password" "$@"; }

# The bootstrap superuser creates credentials and databases only inside this disposable cluster.
# The packaged application will see only the restricted login.
bootstrap_sql postgres >"$work/pg-roles.log" 2>&1 <<'SQL' || fail 'cannot provision restricted database role'
\getenv app_password SMOKE_DB_PASSWORD
CREATE ROLE retail_smoke_app LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS
    PASSWORD :'app_password';
CREATE DATABASE retail_smoke OWNER retail_smoke_app;
CREATE DATABASE retail_smoke_protected OWNER smoke_bootstrap;
REVOKE CONNECT ON DATABASE postgres, template0, template1, retail_smoke_protected FROM PUBLIC;
SQL
role_check=$(app_sql retail_smoke 2>"$work/pg-check.log" <<'SQL'
SELECT session_user = 'retail_smoke_app' AND rolcanlogin AND NOT
       (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls)
   AND NOT EXISTS (SELECT FROM pg_auth_members WHERE member = pg_roles.oid)
   AND ARRAY(SELECT datname::text FROM pg_database WHERE datdba = pg_roles.oid) = ARRAY['retail_smoke']
   AND NOT EXISTS (SELECT FROM pg_database WHERE datname <> 'retail_smoke'
                   AND has_database_privilege(session_user, datname, 'CONNECT'))
FROM pg_roles WHERE rolname = session_user;
SQL
) || fail 'cannot verify restricted database role'
[[ "$role_check" == t ]] || fail 'application role has unexpected database or cluster privileges'

# The packaged mode still executes its own self-contained apphost. No site config or integrations.
start_server() {
    local log=$1 db=$2
    shift 2
    (
        cd -- "$work/home"
        exec env -i PATH=/usr/bin:/bin HOME="$work/home" TMPDIR="$work" LC_ALL=C \
            DOTNET_EnableDiagnostics=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_BUNDLE_EXTRACT_BASE_DIR="$work/bundle" \
            JournalPort="$serverport" RetailAdmin__Login=admin RetailAdmin__Password="$admin_password" \
            RetailRegisterPin__Pepper="$pin_pepper" \
            ConnectionStrings__Journal="Host=127.0.0.1;Port=$dbport;Username=retail_smoke_app;Database=$db;Password=$db_password;Timeout=2" \
            "${runtime_env[@]}" "${launch[@]}" "$@"
    ) >"$work/$log" 2>&1 &
    server_pid=$!
}

expect_refused_start() {
    local db=$1 log=$2 expected=$3
    shift 3
    {
        start_server "$log" "$db" "$@"
        wait_server 150 || return 1
        if wait "$server_pid"; then
            server_pid=
            return 1
        fi
        server_pid=
    } 2>"$work/shell-$log" # Suppress the shell's diagnostic for the expected .NET abort.
    ! grep -Fq 'Now listening on:' "$work/$log" && grep -Fq "$expected" "$work/$log"
}
expect_refused_start retail_smoke_protected protected-start.log '42501: permission denied for database "retail_smoke_protected"' ||
    fail 'expected the database to deny packaged server CONNECT with SQLSTATE 42501 before binding'
printf 'PASS PostgreSQL 17: restricted application role owns only fixture database; protected database denied CONNECT (42501)\n'

# Same application login, credentials and database as the positive test. Remove only
# the schema's CREATE privilege and require the precise PostgreSQL authorization error.
bootstrap_sql retail_smoke -c 'REVOKE CREATE ON SCHEMA public FROM pg_database_owner' \
    >"$work/pg-deny-create.log" 2>&1 || fail 'cannot restrict the application schema for the negative startup'
expect_refused_start retail_smoke denied-start.log '42501: permission denied for schema public' ||
    fail 'expected startup to refuse schema creation with PostgreSQL SQLSTATE 42501 before binding'
relations=$(app_sql retail_smoke -c "SELECT count(*) FROM pg_class WHERE relnamespace = 'public'::regnamespace" \
    2>"$work/pg-schema.log") || fail 'cannot inspect database after refused startup'
[[ "$relations" == 0 ]] || fail 'startup without privileges left schema objects'
printf 'PASS PostgreSQL 17: missing schema CREATE refused startup (42501) before listening; no objects created\n'
bootstrap_sql retail_smoke -c 'GRANT CREATE ON SCHEMA public TO pg_database_owner' \
    >"$work/pg-allow-create.log" 2>&1 || fail 'cannot restore the fixture schema privilege'
# Read the actual upper migration from the disposable database, not a second copy of the server cap.
migrate_only() {
    local log=$1
    start_server "$log" retail_smoke --migrate-only
    wait_server 200 || fail 'offline migration did not exit'
    wait "$server_pid" || fail 'offline migration failed'
    server_pid=
    if grep -Fq 'Now listening on:' "$work/$log"; then fail 'migrate-only started a listener'; fi
}
migrate_only fresh-migrate.log
current=$(app_sql retail_smoke -c 'SELECT max(version) FROM inventory_schema')
[[ "$current" =~ ^[1-9][0-9]{0,7}$ ]] || fail 'invalid migrated version'
grep -Fxq "retail-schema:$current" "$work/fresh-migrate.log" || fail 'migration result differs from the ledger'
future=$((current + 1))
warehouse_id='01920111-1111-7000-8000-000000000001'
app_sql retail_smoke -c "INSERT INTO inventory_warehouse(id,name,source_system,source_id) VALUES
    ('$warehouse_id','Preserved stockroom','schema_smoke','existing-row');
    INSERT INTO inventory_schema VALUES ($future)" >/dev/null

# Catch even a no-op CREATE in the first module, not only committed changes in the inventory module.
bootstrap_sql retail_smoke >/dev/null <<'SQL' || fail 'cannot install synthetic DDL sentinel'
CREATE FUNCTION smoke_refuse_ddl() RETURNS event_trigger LANGUAGE plpgsql
    AS $$ BEGIN RAISE EXCEPTION 'Unexpected DDL against a future schema'; END $$;
CREATE EVENT TRIGGER smoke_refuse_ddl ON ddl_command_start EXECUTE FUNCTION smoke_refuse_ddl();
SQL
state() {
    app_sql retail_smoke -c "SELECT oid, relkind, relname FROM pg_class WHERE relnamespace = 'public'::regnamespace ORDER BY oid;
        SELECT version FROM inventory_schema ORDER BY version;
        SELECT * FROM inventory_warehouse WHERE id = '$warehouse_id'"
}
state >"$work/before-future"
for mode in direct migrate; do
    args=()
    if [[ $mode == migrate ]]; then args=(--migrate-only); fi
    expect_refused_start retail_smoke "future-$mode.log" "Inventory schema $future is newer than supported version $current." "${args[@]}" ||
        fail "future schema not refused before migrations and listener: $mode"
    state >"$work/after-future"
    cmp -s "$work/before-future" "$work/after-future" || fail 'refused start changed the fixture'
done
printf 'PASS schema %d: direct and migrate-only fail before DDL and listening; ledger, relations and data untouched\n' "$future"
bootstrap_sql retail_smoke -c 'DROP EVENT TRIGGER smoke_refuse_ddl; DROP FUNCTION smoke_refuse_ddl()' >/dev/null
app_sql retail_smoke -c "DELETE FROM inventory_schema WHERE version = $future" >/dev/null
unset bootstrap_password

# Reconstruct two historical starting points by removing exactly the migrations' objects,
# in reverse dependency order. Only run against this harness's own throwaway DB.
rewind_cash_return_migration() {
    app_sql retail_smoke -c 'BEGIN; DROP TABLE inventory_register_cash_return_part;
        ALTER TABLE inventory_register_return DROP COLUMN cash_parts_recorded;
        DELETE FROM inventory_schema WHERE version = 37; COMMIT' >/dev/null
}
rewind_cash_return_migration
app_sql retail_smoke -c 'BEGIN; DROP TABLE inventory_reception_product, inventory_reception;
    DELETE FROM inventory_schema WHERE version = 36; COMMIT' >/dev/null
[[ $(app_sql retail_smoke -c 'SELECT max(version) FROM inventory_schema') == 35 ]] || fail 'wrong historical baseline'
migrate_only old-migrate.log
grep -Fxq "retail-schema:$current" "$work/old-migrate.log" || fail 'could not migrate from historical schema 35'
rewind_cash_return_migration
previous=$((current - 1))
[[ $(app_sql retail_smoke -c 'SELECT max(version) FROM inventory_schema') == "$previous" ]] || fail 'wrong predecessor'

start_server server.log retail_smoke
unset pin_pepper
# Verify this app reached its own bind before probing the port.
started=false
for attempt in {1..100}; do
    kill -0 "$server_pid" 2>/dev/null || fail 'packaged server exited during startup'
    if grep -Fq "Now listening on: http://localhost:$serverport" "$work/server.log"; then
        started=true
        break
    fi
    sleep 0.2
done
"$started" || fail 'packaged server did not start listening within the deadline'

probe() {
    clean_env "$curl_bin" -q --silent --noproxy '*' --proto '=http' --http2-prior-knowledge \
        --connect-timeout 1 --max-time 5 --output "$work/response" --write-out '%{http_version} %{http_code}' \
        "http://127.0.0.1:$serverport/health/$1"
}
health_is() {
    local result
    result=$(probe "$1") &&
        [[ "$result" == "2 $2" && $(<"$work/response") == "$3" ]]
}
health_is live 200 Healthy || fail 'expected HTTP/2 200 Healthy from /health/live'
health_is ready 200 Healthy || fail 'expected HTTP/2 200 Healthy from /health/ready'
schema_owner=$(app_sql retail_smoke 2>"$work/pg-migrated.log" <<'SQL'
SELECT count(*) = 3 AND bool_and(pg_get_userbyid(relowner) = session_user)
FROM pg_class WHERE relnamespace = 'public'::regnamespace AND relkind = 'r'
  AND relname IN ('audit_head', 'access_schema', 'inventory_schema');
SQL
) || fail 'cannot inspect migrated schema ownership'
[[ "$schema_owner" == t ]] || fail 'expected the restricted application role to create the server tables'
[[ $(app_sql retail_smoke -c "SELECT count(*) = $current AND min(version) = 1 AND max(version) = $current AND
    to_regclass('inventory_reception_product') IS NOT NULL AND to_regclass('inventory_reception') IS NOT NULL AND
    to_regclass('inventory_register_cash_return_part') IS NOT NULL AND to_regclass('inventory_register_cash_return_source') IS NOT NULL AND
    to_regclass('inventory_register_cash_return_history') IS NOT NULL AND
    EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='public'
        AND table_name='inventory_register_return' AND column_name='cash_parts_recorded' AND is_nullable='NO')
    FROM inventory_schema") == t ]] ||
    fail 'supported predecessor was not fully upgraded'
[[ $(app_sql retail_smoke -c "SELECT count(*) FROM inventory_warehouse WHERE id = '$warehouse_id' AND
    name = 'Preserved stockroom' AND source_system = 'schema_smoke' AND source_id = 'existing-row' AND store_id IS NULL") == 1 ]] ||
    fail 'upgrading lost existing warehouse data'
app_sql retail_smoke -c "INSERT INTO inventory_schema VALUES ($future)" >/dev/null
health_is ready 503 Unhealthy || fail 'running server must not advertise ready on future schema'
health_is live 200 Healthy || fail 'schema incompatibility is not a liveness failure'
app_sql retail_smoke -c "DELETE FROM inventory_schema WHERE version = $future" >/dev/null
health_is ready 200 Healthy || fail 'readiness did not recover on the supported schema'
printf 'PASS empty DB, 35 -> %d, %d -> %d with preserved warehouse; ready 200 -> 503 -> 200 on schema %d -> %d -> %d\n' \
    "$current" "$previous" "$current" "$current" "$future" "$current"
if [[ -n "$touch_tests" ]]; then
    # The migration fixture is no longer needed. Remove only the row proved above
    # from this private database so the checkout test still verifies first use.
    [[ $(app_sql retail_smoke -c "WITH removed AS (
        DELETE FROM inventory_warehouse WHERE id = '$warehouse_id'
          AND source_system = 'schema_smoke' AND source_id = 'existing-row'
        RETURNING id) SELECT count(*) FROM removed") == 1 ]] ||
        fail 'could not isolate migration warehouse from the checkout fixture'
fi
unset db_password
printf 'PASS PostgreSQL 17: restricted application role initialized audit, access and inventory schema\n'
printf 'PASS HTTP/2: live=200 ready=200\n'

if [[ -n "$touch_tests" ]]; then
    if ! clean_env DOTNET_ROOT="${DOTNET_ROOT:-}" DOTNET_CLI_HOME="$work/home" DOTNET_NOLOGO=1 \
        DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 AVALONIA_TELEMETRY_OPTOUT=1 \
        KKM_PIN_UI_LIVE=disposable-loopback RETAIL_KKT_DRIVER=emulator JournalPort="$serverport" \
        RetailAdmin__Login=admin RetailAdmin__Password="$admin_password" \
        timeout --kill-after=5s 90s "$dotnet_bin" vstest "$touch_tests" \
        "--TestCaseFilter:FullyQualifiedName~$touch_case" "--ResultsDirectory:$work" \
        '--Logger:trx;LogFileName=touch.trx'; then
        fail 'headless touch checkout test failed'
    fi
    # Some VSTest versions return success when a filter matched no compiled tests.
    if ! clean_env "$python_bin" - "$work/touch.trx" "$touch_case" <<'PYTHON'
import sys
import xml.etree.ElementTree as ET
root = ET.parse(sys.argv[1]).getroot()
results = root.findall("{*}Results/{*}UnitTestResult")
if len(results) != 1 or results[0].get("outcome") != "Passed" or sys.argv[2] not in results[0].get("testName", ""):
    raise SystemExit("Expected exactly one passing compiled live checkout test")
PYTHON
    then
        fail 'headless checkout did not run exactly one expected case'
    fi
    printf 'PASS headless touch scenario: %s\n' "$touch_evidence"
fi
unset admin_password

# Distinguish readiness from liveness with an outage of this private database.
pg_stop || fail 'cannot stop the disposable database for the readiness check'
health_is live 200 Healthy || fail 'liveness must remain HTTP/2 200 while PostgreSQL is down'
health_is ready 503 Unhealthy || fail 'readiness must be HTTP/2 503 while PostgreSQL is down'
pg_start || fail 'cannot restart the disposable database'
health_is ready 200 Healthy || fail 'readiness must recover to HTTP/2 200 after PostgreSQL restarts'
printf 'PASS HTTP/2: PostgreSQL outage live=200 ready=503, recovery ready=200\n'

kill -TERM "$server_pid" || fail 'cannot signal the packaged server'
wait_server 150 || fail 'packaged server did not exit within 15 seconds of SIGTERM'
if wait "$server_pid"; then
    server_pid=
else
    server_pid=
    fail 'packaged server did not exit cleanly after SIGTERM'
fi
if probe live >/dev/null 2>&1; then fail 'HTTP listener is still responding after shutdown'; fi
pg_stop || fail 'cannot stop disposable PostgreSQL'
rm -rf -- "$work" || fail 'cannot remove private fixture'
[[ ! -e "$work" ]] || fail 'private fixture remains after cleanup'
printf 'PASS %s: graceful SIGTERM exit, PostgreSQL stopped, private fixture removed\n' "$smoke_label"
