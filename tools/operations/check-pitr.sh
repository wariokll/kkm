#!/usr/bin/env bash
# Disposable PostgreSQL 17 test only; never consume a site connection or data.
set -euo pipefail
umask 077
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
port_a=${1:-55781}
port_b=${2:-55782}
[[ "$port_a" =~ ^[0-9]{4,5}$ && "$port_b" =~ ^[0-9]{4,5}$ && "$port_a" != "$port_b" ]] || exit 1
export PGHOST=127.0.0.1 PGUSER=wal_fixture PGDATABASE=postgres
unset PGSERVICE PGSERVICEFILE PGOPTIONS PGHOSTADDR PGSSLROOTCERT PGSSLCERT PGSSLKEY PGREQUIRESSL
export PGSSLMODE=disable PGCONNECT_TIMEOUT=3 PGPASSWORD=$(openssl rand -hex 24)
printf '%s\n' "$PGPASSWORD" > "$work/password"
primary="$work/primary"
replica="$work/replica"
recover="$work/recover"
cleanup() {
    local rc=$?
    for dir in "$replica" "$recover" "$primary"; do
        if [ -f "$dir/postmaster.pid" ]; then pg_ctl -D "$dir" -m fast -w stop >/dev/null || true; fi
    done
    if (( rc )); then for log in "$work"/*.log; do [ ! -f "$log" ] || tail -30 "$log" >&2; done; fi
    rm -rf -- "$work"
}
trap cleanup EXIT
mkdir "$work/archive"
age-keygen -o "$work/identity" >/dev/null 2>&1
recipient=$(age-keygen -y "$work/identity")
initdb -D "$primary" -U "$PGUSER" --auth=scram-sha-256 --pwfile="$work/password" \
    --locale=C --encoding=UTF8 --wal-segsize=1 >/dev/null
test "$(cat "$primary/PG_VERSION")" = 17
# Build a shell command safely and quote that string as a PostgreSQL conf value.
python3 - "$primary/postgresql.conf" archive_command "$here" "$work" "$recipient" <<'PY'
import os, shlex, sys
config, directive, here, work, recipient = sys.argv[1:]
words = [sys.executable, "-B", os.path.join(here, "retail_wal.py"), "archive", os.path.join(work, "archive"),
         "%f", "%p", recipient]
value = shlex.join(words).replace("%f", '"%f"').replace("%p", '"%p"').replace("'", "''")
with open(config, "a") as out:
    print("archive_mode = on", f"{directive} = '{value}'", sep="\n", file=out)
PY
start() {
    local folder=$1 port=$2 log=$3
    pg_ctl -D "$folder" -l "$log" -o "-h 127.0.0.1 -c unix_socket_directories='' -p $port -c shared_buffers=32MB -c jit=off" -w start >/dev/null
}
sql() {
    local port=$1
    shift
    psql --no-password -XAt -v ON_ERROR_STOP=1 -p "$port" -c "$1"
}
start "$primary" "$port_a" "$work/primary.log"
sql "$port_a" "CREATE TABLE drill(data text PRIMARY KEY); INSERT INTO drill VALUES ('base');" >/dev/null
pg_basebackup -D "$recover" --port="$port_a" --wal-method=stream --checkpoint=fast --no-password
pg_verifybackup "$recover" >/dev/null
pg_basebackup -D "$replica" --port="$port_a" --wal-method=stream --checkpoint=fast --no-password --write-recovery-conf
start "$replica" "$port_b" "$work/replica.log"
sql "$port_a" "INSERT INTO drill VALUES ('before');" >/dev/null
sql "$port_a" "SELECT pg_create_restore_point('fixture_before_loss');" >/dev/null
sql "$port_a" "INSERT INTO drill VALUES ('after');" >/dev/null
live=false
for attempt in {1..20}; do
    if [ "$(sql "$port_b" "SELECT pg_is_in_recovery() AND count(*)=3 FROM drill;")" = t ]; then
        live=true; break
    fi
    sleep 1
done
"$live"
name=$(sql "$port_a" 'SELECT pg_walfile_name(pg_current_wal_insert_lsn());')
sql "$port_a" 'SELECT pg_switch_wal();' >/dev/null
for attempt in {1..25}; do
    if [ -f "$work/archive/$name/wal.age" ]; then break; fi
    sleep 1
done
test -s "$work/archive/$name/wal.age"
# Stop the primary: point-in-time recovery can only obtain WAL from age archive.
pg_ctl -D "$primary" -m fast -w stop >/dev/null
test ! -e "$primary/postmaster.pid"
pg_ctl -D "$replica" -w promote >/dev/null
test "$(sql "$port_b" "SELECT NOT pg_is_in_recovery() AND count(*)=3 FROM drill;")" = t
pg_ctl -D "$replica" -m fast -w stop >/dev/null
touch "$recover/recovery.signal"
python3 - "$recover/postgresql.conf" "$here" "$work" <<'PY'
import os, shlex, sys
config, here, work = sys.argv[1:]
words = [sys.executable, "-B", os.path.join(here, "retail_wal.py"), "restore", os.path.join(work, "archive"),
         "%f", "%p", os.path.join(work, "identity")]
value = shlex.join(words).replace("%f", '"%f"').replace("%p", '"%p"').replace("'", "''")
with open(config, "a") as out:
    print(f"restore_command = '{value}'", "recovery_target_name = 'fixture_before_loss'",
          "recovery_target_action = 'pause'", sep="\n", file=out)
PY
start "$recover" "$port_b" "$work/recover.log"
paused=false
for attempt in {1..20}; do
    if [ "$(sql "$port_b" "SELECT pg_is_in_recovery() AND pg_get_wal_replay_pause_state()='paused';")" = t ]; then
        paused=true; break
    fi
    sleep 1
done
"$paused"
test "$(sql "$port_b" "SELECT string_agg(data, ',' ORDER BY data) FROM drill;")" = 'base,before'
printf '%s\n' 'PASS: PostgreSQL 17 streaming replica, isolated promotion and encrypted WAL PITR'
