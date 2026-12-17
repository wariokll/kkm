#!/usr/bin/env bash
# Real emulator fixture only. No service, terminal, register enrollment or outside data.
set -euo pipefail
umask 077
[[ $# == 1 && $(id -u) != 0 ]] || { echo 'Usage (non-root): run-pilot-shift-evidence-lab.sh BENCHMARK_DLL' >&2; exit 2; }
tool="$(cd -- "$(dirname -- "$0")/../operations" && pwd)/pilot-shift-evidence.py"
client=$(realpath -e -- "$1")
root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
cd "$root"
env -i HOME="$root" PATH="$PATH" DOTNET_ROOT="${DOTNET_ROOT:-}" DOTNET_EnableDiagnostics=0 \
    KKM_PILOT_SHIFT_EVIDENCE_FIXTURE=disposable-emulator-only dotnet "$client" pilot-shift-evidence-fixture "$root"
prepare() {
    # Explicitly checkpoint the fixture's copy; never remove any sidecar to do so.
    python3 -B - "$@" <<'PY'
import hashlib, json, sqlite3, sys
from contextlib import closing
from pathlib import Path
directory = Path(sys.argv[1])
mode = sys.argv[2] if len(sys.argv) > 2 else "wal"
manifest = directory / "manifest.json"
data = json.loads(manifest.read_text())
first = data["copies"][0]
path = directory / first["file"]
if mode == "wal":
    with closing(sqlite3.connect(path)) as db:
        assert db.execute("PRAGMA journal_mode=WAL").fetchone()[0] == "wal"
        assert db.execute("PRAGMA wal_checkpoint(TRUNCATE)").fetchone()[0] == 0
elif mode == "schema":
    with closing(sqlite3.connect(path)) as db:
        db.execute("PRAGMA user_version=7")
elif mode == "totals":
    with closing(sqlite3.connect(path)) as db:
        raw = db.execute("SELECT z_report FROM fiscal_emulator_shift").fetchone()[0]
        report = json.loads(raw)
        report["SaleCount"] += 1
        db.execute("UPDATE fiscal_emulator_shift SET z_report=?", (json.dumps(report).encode(),))
        db.commit()
elif mode == "device":
    first["device_uuid"] = "00000000-0000-0000-0000-000000000001"
else:
    raise AssertionError(mode)
assert not any(Path(str(path) + suffix).exists() for suffix in ("-wal", "-shm", "-journal"))
first["sha256"] = hashlib.sha256(path.read_bytes()).hexdigest()
manifest.write_text(json.dumps(data))
PY
}
prepare closed
digest() { sha256sum -- "$1/manifest.json" | cut -d ' ' -f1; }
fingerprint() { sha256sum -- "$1/manifest.json" "$1"/snapshot-*.sqlite; }
before=$(fingerprint closed)
expected=$(digest closed)
python3 -B "$tool" "$root/closed" --manifest-sha256 "$expected" "$root/evidence"
test "$before" = "$(fingerprint closed)"
test -z "$(find closed \( -name '*-wal' -o -name '*-shm' -o -name '*-journal' \) -print -quit)"
python3 -B - "$expected" <<'PY'
import csv, hashlib, json, sys
from pathlib import Path
csv_file = Path("evidence/shift-evidence.csv")
manifest = json.loads(Path("evidence/evidence-manifest.json").read_text())
assert manifest["copy_manifest_sha256"] == sys.argv[1]
assert manifest["evidence_sha256"] == hashlib.sha256(csv_file.read_bytes()).hexdigest()
assert manifest["valid_pilot_shift_input"] is False
assert {"day", "sales", "failed", "p95_ms", "support", "gis_manual", "recovery_s", "critical"} == set(manifest["pilot_fields_not_inferred"])
assert {p.name for p in Path("evidence").iterdir()} == {"shift-evidence.csv", "evidence-manifest.json"}
with csv_file.open() as file:
    rows = list(csv.DictReader(file))
assert len(rows) == 2 and manifest["overnight_shift_count"] == 1
a, b = rows
assert a["device_uuid"] != b["device_uuid"] and a["shift_uuid"] != b["shift_uuid"]
assert a["fiscal_shift_number"] == b["fiscal_shift_number"] == "1"
assert a["opened_local_day"] == "2025-01-08" and a["closed_local_day"] == "2025-01-09" and a["overnight"] == "yes"
assert b["overnight"] == "no" and b["fiscalized_returns"] == "0"
assert a["fiscalized_sales"] == "1" and a["fiscalized_returns"] == "1" and a["sales_kopecks"] == a["returns_kopecks"] == "110"
for path in Path("evidence").iterdir():
    assert "not-exported" not in path.read_text()
print("PASS: real checkpointed WAL copy, distinct devices with shift 1, overnight dates, separate fiscalized return, source SHA unchanged, no pilot metrics fabricated")
PY
refuses() {
    local bundle=$1 digest=$2 reason=$3
    if python3 -B "$tool" "$root/$bundle" --manifest-sha256 "$digest" "$root/refused" > refusal.json; then
        exit 1
    else
        test "$?" -eq 2
    fi
    grep -Fq "$reason" refusal.json
    test ! -e refused
    printf 'PASS refusal: %s\n' "$reason"
}
refuses open "$(digest open)" open_shift_in_copy
refuses closed "$(printf '0%.0s' {1..64})" manifest_checksum_mismatch
for suffix in wal shm journal; do
    cp -R closed "sidecar-$suffix"
    : > "sidecar-$suffix/snapshot-1.sqlite-$suffix"
    refuses "sidecar-$suffix" "$expected" sqlite_sidecar_present
    test -f "sidecar-$suffix/snapshot-1.sqlite-$suffix"
done
cp -R closed wrong-bytes
printf 'changed' >> wrong-bytes/snapshot-1.sqlite
refuses wrong-bytes "$expected" copy_checksum_mismatch
for mode in schema totals device; do
    cp -R closed "wrong-$mode"
    prepare "wrong-$mode" "$mode"
    case "$mode" in
      schema) reason=unsupported_or_corrupt_fiscal_schema ;;
      totals) reason=z_report_totals_do_not_match_documents ;;
      device) reason=manifest_device_does_not_match_copy ;;
    esac
    refuses "wrong-$mode" "$(digest "wrong-$mode")" "$reason"
done
cp -R closed unexpected-file
: > unexpected-file/stock-cache.db
refuses unexpected-file "$expected" bundle_must_contain_only_verified_copies_and_manifest
cp -R closed linked
rm -- linked/snapshot-1.sqlite
ln -s "$root/closed/snapshot-1.sqlite" linked/snapshot-1.sqlite
refuses linked "$expected" invalid_or_unavailable_shift_evidence
cp -R closed duplicate-device
python3 -B - <<'PY'
import json
from pathlib import Path
path = Path("duplicate-device/manifest.json")
doc = json.loads(path.read_text())
doc["copies"][1]["device_uuid"] = doc["copies"][0]["device_uuid"]
path.write_text(json.dumps(doc))
PY
refuses duplicate-device "$(digest duplicate-device)" duplicate_device_register_or_copy
