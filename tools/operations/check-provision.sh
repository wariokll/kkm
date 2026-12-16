#!/usr/bin/env bash
# Fresh, disposable local server and PostgreSQL only. Never use a site database.
set -euo pipefail
umask 077
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
server=${1:-"$repo/src/Retail.Server/bin/Release/net10.0/Retail.Server.dll"}
setup=${2:-"$repo/tools/Retail.Provision/bin/Release/net10.0/Retail.Provision.dll"}
test -f "$server" && test -f "$setup"
# Do not inherit site or platform-service credentials, addresses, or devices.
if [[ "${RETAIL_PROVISION_FIXTURE:-}" != "local-only" ]]; then
    echo 'Set RETAIL_PROVISION_FIXTURE=local-only for a disposable cluster.' >&2
    exit 1
fi
root=$(mktemp -d)
port_pg=${3:-55783}
port_app=${4:-55784}
[[ "$port_pg" =~ ^[0-9]{4,5}$ && "$port_app" =~ ^[0-9]{4,5}$ && "$port_pg" != "$port_app" ]] || exit 1
export PGHOST=127.0.0.1 PGPORT="$port_pg" PGUSER=provision_fixture PGDATABASE=provision_fixture
export PGPASSWORD=$(openssl rand -hex 24)
unset PGHOSTADDR PGOPTIONS PGSERVICE PGSERVICEFILE PGSSLROOTCERT PGSSLCERT PGSSLKEY PGREQUIRESSL
export PGSSLMODE=disable PGCONNECT_TIMEOUT=3
printf '%s\n' "$PGPASSWORD" > "$root/password"
pid=""
cleanup() {
    local rc=$?
    if [ -n "$pid" ]; then kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; fi
    if [ -f "$root/pg/postmaster.pid" ]; then pg_ctl -D "$root/pg" -m fast -w stop >/dev/null || true; fi
    if (( rc )) && [ -f "$root/server.log" ]; then tail -30 "$root/server.log" >&2; fi
    rm -rf -- "$root"
}
trap cleanup EXIT
initdb -D "$root/pg" -U "$PGUSER" --auth=scram-sha-256 --pwfile="$root/password" --locale=C --encoding=UTF8 >/dev/null
test "$(cat "$root/pg/PG_VERSION")" = 17
pg_ctl -D "$root/pg" -l "$root/pg.log" -o "-h 127.0.0.1 -c unix_socket_directories='' -p $PGPORT -c shared_buffers=32MB -c jit=off" -w start >/dev/null
createdb
dotnet "$setup" --new "http://127.0.0.1:$port_app" "$root/plan.json"
dotnet "$setup" --check "$root/plan.json"  # This must succeed while there is no server.
if dotnet "$setup" "$root/plan.json"; then echo 'Missing --apply succeeded' >&2; exit 1; fi
python3 - "$root/plan.json" "$root/invalid.json" <<'PY'
import json, sys
d = json.load(open(sys.argv[1]))
d["externalToken"] = "placeholder"
with open(sys.argv[2], "w") as file:
    json.dump(d, file)
PY
if dotnet "$setup" --check "$root/invalid.json"; then echo 'Unexpected field accepted' >&2; exit 1; fi
admin_password=$(openssl rand -hex 24)
env -i HOME="$root" PATH="$PATH" DOTNET_ROOT="${DOTNET_ROOT:-}" DOTNET_EnableDiagnostics=0 \
    JournalPort="$port_app" RetailAdmin__Login=admin RetailAdmin__Password="$admin_password" \
    ConnectionStrings__Journal="Host=127.0.0.1;Port=$PGPORT;Username=$PGUSER;Database=$PGDATABASE;Password=$PGPASSWORD" \
    dotnet "$server" > "$root/server.log" 2>&1 &
pid=$!
ready=false
for attempt in {1..30}; do
    if grep -q 'Now listening' "$root/server.log"; then ready=true; break; fi
    if ! kill -0 "$pid"; then exit 1; fi
    sleep 1
done
"$ready"
export RetailSetup__Login=admin RetailSetup__Password="$admin_password"
test "$(psql -XAtw -c 'SELECT count(*) FROM inventory_organization;')" = 0
dotnet "$setup" --apply "$root/plan.json" > "$root/first.json"
dotnet "$setup" --apply "$root/plan.json" > "$root/replay.json"
python3 - "$root/plan.json" "$root/first.json" "$root/replay.json" "$root/conflict.json" <<'PY'
import json, sys
plan, first, replay = (json.load(open(path)) for path in sys.argv[1:4])
assert first["created"] == 3 and replay["created"] == 0
assert all(plan[key]["id"] == replay[key + "Id"] for key in ("organization", "store", "warehouse"))
plan["store"]["name"] = "Conflicting name"
with open(sys.argv[4], "w") as file:
    json.dump(plan, file)
PY
if dotnet "$setup" --apply "$root/conflict.json"; then echo 'Existing topology was overwritten' >&2; exit 1; fi
test "$(psql -XAtw -c 'SELECT count(*) FROM inventory_organization;')" = 1
test "$(psql -XAtw -c 'SELECT count(*) FROM inventory_store;')" = 1
test "$(psql -XAtw -c 'SELECT count(*) FROM inventory_warehouse;')" = 1
echo 'PASS: offline plan, explicit apply, topology replay, conflict rejected, initial gRPC stock sync'
