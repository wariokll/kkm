#!/usr/bin/env bash
# Exact opt-in old server/new client marking test. No input database or external provider.
set -euo pipefail
umask 077
export PATH
legacy=$(realpath "${1:?Pass the legacy Retail.Server.dll from 199b2e9}")
client=$(realpath "${2:?Pass the current Retail.Benchmarks.dll}")
test -f "$legacy" && test -f "$client"
for dependency in dotnet python3 openssl initdb pg_ctl createdb; do command -v "$dependency" >/dev/null; done
case $(initdb --version) in
    "initdb (PostgreSQL) 17."*) ;;
    *) echo 'PostgreSQL 17 tools required' >&2; exit 1 ;;
esac
root=$(mktemp -d)
pid=""
cleanup() {
    local rc=$?
    if [ -n "$pid" ]; then kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; fi
    if [ -f "$root/pg/postmaster.pid" ]; then
        env -i HOME="$root" PATH="$PATH" pg_ctl -D "$root/pg" -m fast -w stop >/dev/null || return 1
    fi
    if (( rc )) && [ -f "$root/server.log" ]; then tail -20 "$root/server.log" >&2; fi
    rm -rf -- "$root"
}
trap cleanup EXIT
read -r dbport serverport piotport < <(python3 - <<'PY'
import socket
sockets = [socket.socket(socket.AF_INET, socket.SOCK_STREAM) for _ in range(3)]
for sock in sockets:
    sock.bind(("127.0.0.1", 0))
print(*(sock.getsockname()[1] for sock in sockets))
PY
)
pgpass=$(openssl rand -hex 32)
adminpass=$(openssl rand -hex 32)
printf '%s\n' "$pgpass" > "$root/pgpass"
env -i HOME="$root" PATH="$PATH" initdb -D "$root/pg" -U marked_fixture --auth=scram-sha-256 \
    --pwfile="$root/pgpass" --locale=C --encoding=UTF8 >/dev/null
rm -- "$root/pgpass"
env -i HOME="$root" PATH="$PATH" pg_ctl -D "$root/pg" -l "$root/pg.log" \
    -o "-h 127.0.0.1 -c unix_socket_directories='' -p $dbport -c shared_buffers=64MB -c jit=off" -w start >/dev/null
env -i HOME="$root" PATH="$PATH" PGPASSWORD="$pgpass" createdb -h 127.0.0.1 -p "$dbport" -U marked_fixture marked_fixture
cd "$root"
env -i HOME="$root" TMPDIR="$root" PATH="$PATH" DOTNET_ROOT="${DOTNET_ROOT:-}" DOTNET_EnableDiagnostics=0 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 JournalPort="$serverport" RetailAdmin__Login=admin RetailAdmin__Password="$adminpass" \
    ConnectionStrings__Journal="Host=127.0.0.1;Port=$dbport;Username=marked_fixture;Database=marked_fixture;Password=$pgpass" \
    Logging__LogLevel__Default=Information Integrations__EnableEmulator=true Integrations__Piot__BaseUrl="http://127.0.0.1:$piotport" \
    Integrations__Piot__StoreTimeZone=Europe/Moscow Integrations__Piot__ClientName='Retail test' \
    Integrations__Piot__ClientVersion='0.1.0' Integrations__Piot__ClientId='20d15a2e-6cc3-4ee8-a6c4-e1e20dfd5005' \
    Integrations__Piot__ClientToken=piot-fixture-only Integrations__Piot__TimeoutMilliseconds=2000 \
    Integrations__Piot__Groups__8__RequireExpiration=true \
    dotnet "$legacy" > "$root/server.log" 2>&1 &
pid=$!
ready=false
for attempt in {1..30}; do
    if grep -q 'Now listening' "$root/server.log"; then ready=true; break; fi
    if ! kill -0 "$pid"; then exit 1; fi
    sleep 1
done
"$ready"
env -i HOME="$root" TMPDIR="$root" PATH="$PATH" DOTNET_ROOT="${DOTNET_ROOT:-}" DOTNET_EnableDiagnostics=0 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 KKM_MARKED_AGE_LIVE=disposable-loopback \
    RetailAdmin__Login=admin RetailAdmin__Password="$adminpass" \
    dotnet "$client" marking-age-legacy-lab "http://127.0.0.1:$serverport" "$piotport"
