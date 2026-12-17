#!/usr/bin/env bash
# Disposable fixture. Never pass a live register data directory.
set -euo pipefail
umask 077
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
native=$(realpath "${1:?Pass the tested SQLCipher library}")
sqlcipher=$(realpath "${2:?Pass the matching SQLCipher CLI}")
publish=$(realpath "${3:?Pass the new Linux register publish directory}")
app="$publish/Retail.Register.Desktop"
test -x "$sqlcipher" && test -x "$app"
test "$("$sqlcipher" :memory: 'PRAGMA cipher_version;')" != ""
root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
mkdir "$root/bin-root" "$root/fixture" "$root/scratch" "$root/home"
export HOME="$root/home" TMPDIR="$root/scratch" RETAIL_KKT_DRIVER=emulator
export RETAIL_SQLCIPHER_LIBRARY="$native"
export RETAIL_SQLCIPHER_SHA256=$(sha256sum -- "$native" | cut -d ' ' -f1)
export RETAIL_SQLITE_KEY_FILE="$root/key"
openssl rand -hex 32 > "$RETAIL_SQLITE_KEY_FILE"
openssl rand -hex 32 > "$root/wrong-key"

python3 - "$root/fixture/Fixture.csproj" "$repo" <<'PY'
from pathlib import Path
import sys
import xml.etree.ElementTree as ET
root = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
group = ET.SubElement(root, "PropertyGroup")
for k, v in {"TargetFramework": "net10.0", "OutputType": "Exe", "ImplicitUsings": "enable"}.items():
    ET.SubElement(group, k).text = v
ET.SubElement(ET.SubElement(root, "ItemGroup"), "ProjectReference",
              Include=str(Path(sys.argv[2]) / "src/Retail.Register/Retail.Register.csproj"))
ET.ElementTree(root).write(sys.argv[1])
PY
cat > "$root/fixture/Program.cs" <<'CS'
using Retail.Register;
RegisterDatabase.ConfigureFromEnvironment();
var path = Directory.CreateDirectory(args[1]).FullName;
_ = new StockCache(Path.Combine(path, "stock-cache.db"));
var device = new CashFiscalEmulator(Path.Combine(path, "fiscal-emulator.db"));
var terminal = new CardTerminalEmulator(Path.Combine(path, "card-terminal-emulator.db"));
var token = CancellationToken.None;
var actor = new FiscalOperator(Guid.CreateVersion7(), "setup-fixture");
_ = await terminal.FindAsync(new(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), 1), token);
if (args[0] == "open")
    await device.OpenShiftAsync(Guid.CreateVersion7(), actor, token);
else if (await device.GetOpenShiftAsync(token) is { } shift)
    await device.CloseShiftAsync(shift.Id, actor, token);
CS
dotnet build "$root/fixture" --artifacts-path "$root/fixture-artifacts" -c Release -m:1 -nr:false \
    -p:UseSharedCompilation=false -p:NuGetAudit=false > "$root/fixture.log" || { tail -30 "$root/fixture.log"; exit 1; }
fixture="$root/fixture-artifacts/bin/Fixture/release/Fixture.dll"
data="$root/encrypted"
export RETAIL_REGISTER_DATA="$data"
dotnet "$fixture" open "$data"
op() { python3 -B "$here/retail_register_update.py" --root "$root/bin-root" --data "$data" "$@"; }
must_refuse() {
    if "$@" > "$root/refusal" 2>&1; then
        echo 'A maintenance refusal was expected' >&2
        exit 1
    fi
}
sql() {
    local key
    key=$(<"$RETAIL_SQLITE_KEY_FILE")
    {
        printf 'PRAGMA key="x\x27%s\x27";\n' "$key"
        printf '%s\n' "$2"
    } | "$sqlcipher" -batch -bail "$1"
}
assert_no_sidecars() {
    test -z "$(find "$data" -maxdepth 1 \( -name '*-wal' -o -name '*-shm' -o -name '*-journal' \) -print -quit)"
}
must_refuse op enroll "$publish" 0.1.0
grep -q 'Fiscal shift is open' "$root/refusal"
dotnet "$fixture" close "$data"
# Real SQLCipher WAL with a clean checkpoint and no sidecars. Do not remove
# any journal to achieve the condition; the fixture closes its connections.
for db in "$data/"*.db; do
    test "$(sql "$db" 'PRAGMA journal_mode=WAL;' | tail -n 1)" = wal
    sql "$db" 'PRAGMA wal_checkpoint(TRUNCATE);' >/dev/null
done
assert_no_sidecars
op enroll "$publish" 0.1.0
op check > "$root/ready.json"
grep -q '"storage": "sqlcipher"' "$root/ready.json"
assert_no_sidecars
must_refuse env -u RETAIL_SQLITE_KEY_FILE -u RETAIL_SQLCIPHER_LIBRARY -u RETAIL_SQLCIPHER_SHA256 \
    python3 -B "$here/retail_register_update.py" --root "$root/bin-root" --data "$data" check
RETAIL_SQLITE_KEY_FILE="$root/wrong-key" must_refuse op check
must_refuse "$app" --managed-register-cipher-readiness
test ! -s "$root/refusal"
env -u RETAIL_SQLITE_KEY_FILE -u RETAIL_SQLCIPHER_LIBRARY -u RETAIL_SQLCIPHER_SHA256 dotnet "$fixture" close "$root/plain"
mv "$data/card-terminal-emulator.db" "$root/original-card.db"
cp "$root/plain/card-terminal-emulator.db" "$data/card-terminal-emulator.db"
must_refuse op check
mv -f "$root/original-card.db" "$data/card-terminal-emulator.db"
stock_schema=$(sql "$data/stock-cache.db" 'PRAGMA user_version;' | tail -n 1)
test "$stock_schema" = 14
token=0123456789abcdef0123456789abcdef
for unsupported in 13 999; do
    sql "$data/stock-cache.db" "PRAGMA user_version=$unsupported;" > /dev/null
    assert_no_sidecars
    printf '%s\n' "$token" > "$data/.retail-release.lock"
    code=0
    RETAIL_REGISTER_UPDATE_LEASE="$token" "$app" --managed-register-cipher-readiness > "$root/direct" 2>&1 || code=$?
    test "$code" = 5
    test ! -s "$root/direct"
    rm -- "$data/.retail-release.lock"
done
sql "$data/stock-cache.db" "PRAGMA user_version=$stock_schema;" > /dev/null

op pack "$publish" "$root/approved.zip" 0.1.1 0.1.0 > "$root/release.json"
digest=$(sha256sum -- "$root/approved.zip" | cut -d ' ' -f1)
start=$(date -u -d '1 minute ago' --iso-8601=seconds)
through=$(date -u -d '20 minutes' --iso-8601=seconds)
sql "$data/stock-cache.db" "INSERT INTO pending_bonus_payment VALUES('fixture','fixture','fixture','other-cashier','fixture','fixture',1);" > /dev/null
must_refuse op update "$root/approved.zip" "$digest" --start "$start" --through "$through"
grep -q 'Register has pending work' "$root/refusal"
sql "$data/stock-cache.db" "DELETE FROM pending_bonus_payment WHERE receipt_id='fixture';" > /dev/null
sha256sum -- "$data/"*.db > "$root/before.sha"
pointer="$root/bin-root/active.json"
cp -- "$pointer" "$root/before.active.json"
find "$root/bin-root/releases" -mindepth 1 -maxdepth 1 -printf '%f\n' | sort > "$root/versions"
op plan "$root/approved.zip" "$digest" > "$root/plan.json"
python3 - "$root/plan.json" "$digest" <<'PYTHON'
import json
import sys
with open(sys.argv[1]) as source:
    report = json.load(source)
assert report["version"] == "0.1.0"
assert report["candidate_version"] == "0.1.1"
assert report["storage"] == "sqlcipher"
assert report["sha256"] == sys.argv[2]
assert report["authorizes_update"] is False
PYTHON
RETAIL_SQLITE_KEY_FILE="$root/wrong-key" must_refuse op plan "$root/approved.zip" "$digest"
cmp -- "$pointer" "$root/before.active.json"
find "$root/bin-root/releases" -mindepth 1 -maxdepth 1 -printf '%f\n' | sort | cmp - "$root/versions"
sha256sum -c "$root/before.sha"
assert_no_sidecars
op update "$root/approved.zip" "$digest" --start "$start" --through "$through"
op check | grep -q '"version": "0.1.1"'
assert_no_sidecars
op rollback --start "$start" --through "$through"
op check | grep -q '"version": "0.1.0"'
assert_no_sidecars
sha256sum -c "$root/before.sha"
echo 'PASS: SQLCipher WAL readiness and dry run, safe refusals, controlled update/rollback, no database writes or sidecars'
