#!/usr/bin/env bash
# Start the server from a verified, already unpacked Linux package; never install it.
set -euo pipefail
umask 077
ulimit -c 0

fail() { printf 'Linux server smoke: %s\n' "$*" >&2; exit 1; }
(( $# == 1 )) || fail 'usage: smoke-linux-server.sh PATH/TO/Retail.Server'
[[ "$(uname -s)" == Linux ]] || fail 'Linux is required'
(( EUID != 0 )) || fail 'run as an unprivileged user, not root'
server=$(realpath -e -- "$1") || fail 'server executable not found'
[[ ${server##*/} == Retail.Server && -f "$server" && -x "$server" ]] ||
    fail 'expected the unpacked Retail.Server executable'
serverdir=${server%/*}
for member in Retail.Server.dll Retail.Server.runtimeconfig.json Retail.Server.deps.json libhostfxr.so libcoreclr.so; do
    [[ -s "$serverdir/$member" ]] || fail "missing self-contained package member: $member"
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
for tool in initdb pg_ctl createdb; do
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
    print(db.getsockname()[1], app.getsockname()[1], secrets.token_hex(32), secrets.token_hex(32))
PY
)
read -r dbport serverport db_password admin_password <<<"$configuration"
printf '%s\n' "$db_password" >"$work/pgpass"
clean_env timeout 35s "$initdb" -D "$work/pg" -U retail_smoke --auth=scram-sha-256 \
    --pwfile="$work/pgpass" --locale=C --encoding=UTF8 >"$work/pg-init.log" 2>&1 ||
    fail 'cannot initialize disposable PostgreSQL 17'
rm -- "$work/pgpass"
pg_start() {
    pg -l "$work/pg.log" -o "-h 127.0.0.1 -c unix_socket_directories='' -p $dbport -c shared_buffers=64MB -c jit=off" \
        -w -t 20 start >/dev/null 2>&1
}
pg_start || fail 'cannot start disposable PostgreSQL on loopback'
clean_env PGPASSWORD="$db_password" PGCONNECT_TIMEOUT=3 timeout 10s "$createdb" -h 127.0.0.1 -p "$dbport" \
    -U retail_smoke retail_smoke >/dev/null 2>&1 || fail 'cannot create disposable database'

# Start the apphost directly, with no global .NET, site config, proxy, or integration credentials.
(
    cd -- "$work/home"
    exec env -i PATH=/usr/bin:/bin HOME="$work/home" TMPDIR="$work" LC_ALL=C \
        DOTNET_EnableDiagnostics=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_BUNDLE_EXTRACT_BASE_DIR="$work/bundle" \
        JournalPort="$serverport" RetailAdmin__Login=admin RetailAdmin__Password="$admin_password" \
        ConnectionStrings__Journal="Host=127.0.0.1;Port=$dbport;Username=retail_smoke;Database=retail_smoke;Password=$db_password;Timeout=2" \
        "$server"
) >"$work/server.log" 2>&1 &
server_pid=$!
unset configuration db_password admin_password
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
printf 'PASS HTTP/2: live=200 ready=200\n'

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
printf 'PASS packaged Linux server: graceful SIGTERM exit, PostgreSQL stopped, private fixture removed\n'
