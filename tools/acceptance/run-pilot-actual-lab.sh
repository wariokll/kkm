#!/usr/bin/env bash
# Exact disposable PG17 fixture. No external reference, no server listener.
set -euo pipefail
umask 077
export PATH
[[ $# == 2 && $(id -u) != 0 ]] || { echo 'Usage (non-root): run-pilot-actual-lab.sh SERVER_DLL OFFICE_DLL' >&2; exit 2; }
source_dir="$(cd -- "$(dirname -- "$0")/../operations" && pwd)"
server=$(realpath -e -- "$1"); office=$(realpath -e -- "$2")
for tool in dotnet python3 initdb pg_ctl psql createdb; do command -v "$tool" >/dev/null; done
[[ $(initdb --version) == "initdb (PostgreSQL) 17."* ]] || { echo 'PostgreSQL 17 tools required' >&2; exit 2; }

root=$(mktemp -d)
pg() { env -i HOME="$root" PATH="$PATH" pg_ctl -D "$root/pg" "$@"; }
cleanup() {
    local rc=$?
    if [[ -f "$root/pg/postmaster.pid" ]] && ! pg -m fast -w -t 15 stop >/dev/null 2>&1; then
        echo 'Disposable PostgreSQL did not stop; directory retained.' >&2
        exit 1
    fi
    rm -rf -- "$root"
    exit "$rc"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
read -r port dbpass readerpass adminpass < <(python3 - <<'PY'
import secrets
import socket
with socket.socket() as sock:
    sock.bind(("127.0.0.1", 0))
    print(sock.getsockname()[1], *(secrets.token_hex(32) for _ in range(3)))
PY
)
printf '%s\n' "$dbpass" > "$root/pgpass"
env -i HOME="$root" PATH="$PATH" initdb -D "$root/pg" -U pilot_fixture --auth=scram-sha-256 \
    --pwfile="$root/pgpass" --locale=C --encoding=UTF8 >/dev/null
rm -- "$root/pgpass"
pg -l "$root/pg.log" -w -t 20 -o "-h 127.0.0.1 -c unix_socket_directories='' -p $port -c shared_buffers=64MB -c jit=off" start >/dev/null
env -i HOME="$root" PATH="$PATH" PGPASSWORD="$dbpass" createdb -h 127.0.0.1 -p "$port" -U pilot_fixture pilot_fixture
cd "$root"
env -i HOME="$root" PATH="$PATH" DOTNET_ROOT="${DOTNET_ROOT:-}" DOTNET_EnableDiagnostics=0 \
    RetailAdmin__Login=admin RetailAdmin__Password="$adminpass" \
    ConnectionStrings__Journal="Host=127.0.0.1;Port=$port;Username=pilot_fixture;Database=pilot_fixture;Password=$dbpass" \
    dotnet "$server" --migrate-only
sql() {
    env -i HOME="$root" PATH="$PATH" PGPASSWORD="$dbpass" READER_PASSWORD="$readerpass" \
        psql -X -q -At -v ON_ERROR_STOP=1 -h 127.0.0.1 -p "$port" -U pilot_fixture -d pilot_fixture "$@"
}
sql <<'SQL'
\getenv pass READER_PASSWORD
CREATE ROLE pilot_reader LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD :'pass';
GRANT SELECT ON inventory_warehouse, inventory_product, inventory_lot, inventory_movement TO pilot_reader;
INSERT INTO inventory_organization(id,name,source_system,source_id) VALUES
 ('00000000-0000-0000-0000-000000000001','Synthetic Org','fixture','org');
INSERT INTO inventory_store(id,name,source_system,source_id,organization_id) VALUES
 ('00000000-0000-0000-0000-000000000011','Synthetic 01','fixture','store1','00000000-0000-0000-0000-000000000001'),
 ('00000000-0000-0000-0000-000000000012','Synthetic 02','fixture','store2','00000000-0000-0000-0000-000000000001');
INSERT INTO inventory_warehouse(id,name,source_system,source_id,store_id) VALUES
 ('00000000-0000-0000-0000-000000000021','Synthetic W1','fixture','wh1','00000000-0000-0000-0000-000000000011'),
 ('00000000-0000-0000-0000-000000000022','Synthetic W2','fixture','wh2','00000000-0000-0000-0000-000000000012');
INSERT INTO inventory_product(id,name,source_system,source_id) VALUES
 ('00000000-0000-0000-0000-000000000031','Synthetic Product','fixture','product1');
INSERT INTO inventory_document(id,kind,request) VALUES
 ('00000000-0000-0000-0000-000000000041','receipt','\x'),
 ('00000000-0000-0000-0000-000000000042','sale','\x');
INSERT INTO inventory_lot(id,receipt_id,warehouse_id,product_id,unit_cost_kopecks)
 OVERRIDING SYSTEM VALUE
 SELECT id,'00000000-0000-0000-0000-000000000041'::uuid,warehouse::uuid,
        '00000000-0000-0000-0000-000000000031'::uuid,100
 FROM (VALUES (101,'00000000-0000-0000-0000-000000000021'),(102,'00000000-0000-0000-0000-000000000021'),
              (201,'00000000-0000-0000-0000-000000000022'),(202,'00000000-0000-0000-0000-000000000022'),
              (203,'00000000-0000-0000-0000-000000000022')) AS lots(id,warehouse);
INSERT INTO inventory_movement(document_id, lot_id, quantity_milli) VALUES
 ('00000000-0000-0000-0000-000000000041',101,400),
 ('00000000-0000-0000-0000-000000000041',102,600),
 ('00000000-0000-0000-0000-000000000041',201,1000),
 ('00000000-0000-0000-0000-000000000041',202,125),
 ('00000000-0000-0000-0000-000000000042',202,-125);
SQL
fingerprint() {
    sql -c "SELECT md5(concat((SELECT string_agg(row_to_json(m)::text, ',' ORDER BY lot_id,document_id) FROM inventory_movement m), (SELECT string_agg(row_to_json(l)::text, ',' ORDER BY id) FROM inventory_lot l), (SELECT count(*) FROM audit_entry)))"
}
before=$(fingerprint)
day=$(date -u +%F)
python3 -B - <<'PY'
import json
from pathlib import Path
def id(number):
    return f"00000000-0000-0000-0000-{number:012}"
warehouse = [
    dict(warehouse_id=id(21), store_id=id(11), store="SYNTHETIC-01", warehouse="W01"),
    dict(warehouse_id=id(22), store_id=id(12), store="SYNTHETIC-02", warehouse="W01"),
]
lots = [dict(lot_id=lot, warehouse_id=id(21 if lot < 200 else 22), product_id=id(31), lot=f"L{lot}")
        for lot in (101, 102, 201, 202, 203, 204)]
mapping = dict(format=1, warehouses=warehouse, products=[dict(product_id=id(31), product="00017")], lots=lots)
def save(file, value):
    Path(file).write_text(json.dumps(value), encoding="utf-8")
save("mapping.json", mapping)
save("incomplete.json", dict(mapping, lots=lots[1:]))
save("bad-lot.json", dict(mapping, lots=[dict(lots[0], warehouse_id=id(22)), *lots[1:]]))
save("bad-store.json", dict(mapping, warehouses=[dict(warehouse[0], store_id=id(12), store="SYNTHETIC-02", warehouse="W02"), warehouse[1]]))
PY
export_actual() {
    env -i HOME="$root" PATH="$PATH" DOTNET_ROOT="${DOTNET_ROOT:-}" DOTNET_EnableDiagnostics=0 \
        RetailReports__Connection="Host=127.0.0.1;Port=$port;Username=pilot_reader;Database=pilot_fixture;Password=$readerpass" \
        dotnet "$office" pilot-actual "$@"
}
export_actual "$day" UTC mapping.json actual
for map in incomplete bad-lot bad-store; do
    if export_actual "$day" UTC "$map.json" "$map-output"; then exit 1; fi
    [[ ! -e "$map-output" ]]
done
if export_actual 1990-01-02 UTC mapping.json old-output; then exit 1; fi
[[ ! -e old-output ]]
if export_actual "$day" UTC mapping.json actual; then exit 1; fi
[[ "$before" == "$(fingerprint)" ]]
python3 -B - "$source_dir" "$day" <<'PY'
import csv
import datetime as dt
import hashlib
import json
from pathlib import Path
import sys
sys.path.insert(0, sys.argv[1])
import pilot

data = Path("actual/actual.csv")
manifest = json.loads(Path("actual/manifest.json").read_text())
day = dt.date.fromisoformat(sys.argv[2])
assert data.read_text().splitlines()[0] == pilot.STOCK
assert manifest["actual_sha256"] == hashlib.sha256(data.read_bytes()).hexdigest()
assert manifest["mapping_sha256"] == hashlib.sha256(Path("mapping.json").read_bytes()).hexdigest()
assert manifest["day"] == sys.argv[2] and manifest["time_zone"] == "UTC"
assert manifest["snapshot_mode"] == "current_book_lot_balances" and manifest["captured_utc"].endswith("Z")
assert manifest["csv_rows"] == 4 and manifest["explicit_zero_rows"] == 1
assert {row["lot"]: row["reason"] for row in manifest["not_observed"]} == {"L203": "no_movements", "L204": "not_found"}
actual = pilot.snapshot(data)
reference = actual.copy()
a = (day, "SYNTHETIC-01", "W01", "00017", "L101")
b = (day, "SYNTHETIC-01", "W01", "00017", "L102")
missing = (day, "SYNTHETIC-02", "W01", "00017", "L204")
zero = (day, "SYNTHETIC-02", "W01", "00017", "L202")
assert actual[a] == 400 and actual[b] == 600 and actual[zero] == 0 and missing not in actual
reference[a], reference[b], reference[missing] = 600, 400, 0
assert sum(actual.values()) == sum(reference.values())
# The real evaluator requires a completed day. Artificially move the fixture's
# evaluator clock to tomorrow; the export itself used the actual PostgreSQL clock.
shifts = [(day, store, "REG-01", "1", "1", "0", "1", "0", "0", "0", "0")
          for store in ("SYNTHETIC-01", "SYNTHETIC-02")]
def synthetic_csv(name, header, rows):
    path = Path(name)
    with path.open("w", encoding="utf-8", newline="") as stream:
        writer = csv.writer(stream)
        writer.writerow(header.split(","))
        writer.writerows(rows)
    return path

shift_csv = synthetic_csv("synthetic-shifts.csv", pilot.SHIFTS, shifts)
reference_csv = synthetic_csv("synthetic-reference.csv", pilot.STOCK,
                              ((*key, qty) for key, qty in reference.items()))
report = pilot.evaluate(shift_csv, reference_csv, data, day, 1, ["SYNTHETIC-01", "SYNTHETIC-02"],
                        local_today=day + dt.timedelta(days=1))
result = {row["lot"]: (row["reference_milli"], row["actual_milli"]) for row in report["stock_differences"]}
assert result == {"L101": (600, 400), "L102": (400, 600), "L204": (0, None)}, result
print("Pilot actual passed: current PG17 lot export; stable keys, explicit zero; equal totals but evaluator found two lot swaps and missing-not-zero.")
PY
