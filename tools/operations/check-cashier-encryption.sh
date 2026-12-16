#!/usr/bin/env bash
# Disposable local smoke test; never point this at a real cashier data directory.
set -euo pipefail
umask 077
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
native=$(realpath "${1:?Pass the tested SQLCipher shared library}")
sqlcipher=$(realpath "${2:?Pass the matching SQLCipher CLI}")
app=${3:-"$repo/src/Retail.Register.Desktop/bin/Release/net10.0/Retail.Register.Desktop.dll"}
test -f "$app"
test -x "$sqlcipher"
if [[ $("$sqlcipher" :memory: 'PRAGMA cipher_version;') != 4.* ]]; then
    echo 'Expected a SQLCipher 4 CLI' >&2
    exit 1
fi
root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
cd "$root"
export HOME="$root" RETAIL_REGISTER_DATA="$root/encrypted" RETAIL_KKT_DRIVER=emulator
export RETAIL_SQLCIPHER_LIBRARY="$native"
export RETAIL_SQLCIPHER_SHA256=$(sha256sum -- "$native" | cut -d ' ' -f1)
export RETAIL_SQLITE_KEY_FILE="$root/key"
openssl rand -hex 32 > "$RETAIL_SQLITE_KEY_FILE"
openssl rand -hex 32 > "$root/wrong-key"
dotnet "$app" --kkt-status > "$root/kkt.json"
find "$RETAIL_REGISTER_DATA" -maxdepth 1 -type f -print > "$root/files"
test "$(wc -l < "$root/files")" = 1
db=$(cat "$root/files")
python3 - "$db" "$root/kkt.json" <<'PY'
import json
from pathlib import Path
import sys
with Path(sys.argv[1]).open('rb') as db:
    header = db.read(16)
assert len(header) == 16 and header != b'SQLite format 3\x00'
assert json.loads(Path(sys.argv[2]).read_text())["OpenShift"] is None
PY
check_db() {
    local key
    key=$(<"$1")
    printf "PRAGMA key=\"x'%s'\"; SELECT count(*) FROM fiscal_emulator_device;\n" "$key" |
        "$sqlcipher" -batch -bail -readonly "$db"
}
test "$(check_db "$RETAIL_SQLITE_KEY_FILE" | tail -n1)" = 1
if check_db "$root/wrong-key" > /dev/null 2>&1; then
    echo 'Wrong SQLCipher key accepted' >&2
    exit 1
fi
if RETAIL_SQLITE_KEY_FILE="$root/wrong-key" dotnet "$app" --kkt-status > /dev/null 2>&1; then
    echo 'Cashier accepted a wrong key' >&2
    exit 1
fi
if env -u RETAIL_SQLITE_KEY_FILE -u RETAIL_SQLCIPHER_LIBRARY -u RETAIL_SQLCIPHER_SHA256 \
    dotnet "$app" --kkt-status > /dev/null 2>&1; then
    echo 'Encrypted database opened without key' >&2
    exit 1
fi
if RETAIL_SQLCIPHER_SHA256="$(printf '%064d' 0)" RETAIL_REGISTER_DATA="$root/invalid" \
    dotnet "$app" --kkt-status > /dev/null 2>&1 || [[ -e "$root/invalid" ]]; then
    echo 'Invalid provider configuration did not stop before writing' >&2
    exit 1
fi
test "$(check_db "$RETAIL_SQLITE_KEY_FILE" | tail -n1)" = 1
env -u RETAIL_SQLITE_KEY_FILE -u RETAIL_SQLCIPHER_LIBRARY -u RETAIL_SQLCIPHER_SHA256 \
    RETAIL_REGISTER_DATA="$root/plain" dotnet "$app" --kkt-status > /dev/null
plain=$(find "$root/plain" -maxdepth 1 -type f -print)
sha256sum -- "$plain" > "$root/plain.sha"
if RETAIL_REGISTER_DATA="$root/plain" dotnet "$app" --kkt-status > /dev/null 2>&1; then
    echo 'Existing plaintext unexpectedly accepted in encrypted mode' >&2
    exit 1
fi
sha256sum --status -c "$root/plain.sha"
echo 'PASS: SQLCipher creation, wrong/missing keys rejected, invalid provider refused, plaintext database unchanged'
