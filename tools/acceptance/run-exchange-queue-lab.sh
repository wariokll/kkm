#!/usr/bin/env bash
# Fresh PostgreSQL and HTTP/2 on localhost only. No configured integration adapters.
set -euo pipefail
umask 077
export PATH
[[ $# == 3 && $(id -u) != 0 ]] || { echo 'Usage (non-root): run-exchange-queue-lab.sh SERVER_DLL BENCHMARK_DLL OFFICE_DLL' >&2; exit 2; }
server=$(realpath -e -- "$1"); benchmark=$(realpath -e -- "$2"); office=$(realpath -e -- "$3")
for tool in dotnet python3 initdb pg_ctl createdb; do command -v "$tool" >/dev/null; done
[[ $(initdb --version) == "initdb (PostgreSQL) 17."* ]] || { echo 'PostgreSQL 17 tools are required' >&2; exit 2; }

root=$(mktemp -d)
pid=
cleanup() {
    local rc=$?
    if [[ -n "$pid" ]]; then kill -TERM "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; fi
    if [[ -f "$root/pg/postmaster.pid" ]] &&
        ! env -i HOME="$root" PATH="$PATH" pg_ctl -D "$root/pg" -m fast -w -t 15 stop >/dev/null 2>&1; then
        echo 'Disposable PostgreSQL did not stop; its directory was retained.' >&2
        exit 1
    fi
    if (( rc )) && [[ -f "$root/server.log" ]]; then tail -20 "$root/server.log" >&2; fi
    rm -rf -- "$root"
    exit "$rc"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
read -r dbport serverport dbpass adminpass < <(python3 - <<'PY'
import secrets
import socket
with socket.socket() as db, socket.socket() as server:
    db.bind(("127.0.0.1", 0))
    server.bind(("127.0.0.1", 0))
    print(db.getsockname()[1], server.getsockname()[1], secrets.token_hex(32), secrets.token_hex(32))
PY
)
printf '%s\n' "$dbpass" > "$root/pgpass"
env -i HOME="$root" PATH="$PATH" initdb -D "$root/pg" -U exchange_queue_fixture --auth=scram-sha-256 \
    --pwfile="$root/pgpass" --locale=C --encoding=UTF8 >/dev/null
rm -- "$root/pgpass"
env -i HOME="$root" PATH="$PATH" pg_ctl -D "$root/pg" -l "$root/pg.log" -w -t 20 \
    -o "-h 127.0.0.1 -c unix_socket_directories='' -p $dbport -c shared_buffers=64MB -c jit=off" start >/dev/null
env -i HOME="$root" PATH="$PATH" PGPASSWORD="$dbpass" createdb \
    -h 127.0.0.1 -p "$dbport" -U exchange_queue_fixture exchange_queue_fixture
connection="Host=127.0.0.1;Port=$dbport;Username=exchange_queue_fixture;Database=exchange_queue_fixture;Password=$dbpass"
cd "$root"
env -i HOME="$root" PATH="$PATH" DOTNET_ROOT="${DOTNET_ROOT:-}" DOTNET_EnableDiagnostics=0 \
    JournalPort="$serverport" RetailAdmin__Login=admin RetailAdmin__Password="$adminpass" \
    ConnectionStrings__Journal="$connection" Logging__LogLevel__Default=Information dotnet "$server" >"$root/server.log" 2>&1 &
pid=$!
ready=false
for attempt in {1..100}; do
    kill -0 "$pid" 2>/dev/null || exit 1
    if grep -Fq "Now listening on: http://localhost:$serverport" "$root/server.log"; then ready=true; break; fi
    sleep 0.2
done
"$ready"
env -i HOME="$root" TMPDIR="$root" PATH="$PATH" DOTNET_ROOT="${DOTNET_ROOT:-}" DOTNET_EnableDiagnostics=0 \
    KKM_EXCHANGE_QUEUE_LAB=disposable-loopback RetailAdmin__Login=admin RetailAdmin__Password="$adminpass" \
    ConnectionStrings__Journal="$connection" dotnet "$benchmark" integration-queue-lab "http://127.0.0.1:$serverport" "$office"
