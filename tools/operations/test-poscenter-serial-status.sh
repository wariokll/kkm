#!/usr/bin/env bash
# Linux-only CLI test. Never attempts Windows COM or opens physical hardware.
set -euo pipefail
if [[ $(uname -s) != Linux || $# != 2 || ! -x $1 || ! -f $2 ]]; then
    echo "Usage (Linux only): $0 /path/to/dotnet /path/to/Retail.Register.Desktop.dll" >&2
    exit 2
fi
dotnet=$1
register=$2
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
export DOTNET_CLI_TELEMETRY_OPTOUT=1 AVALONIA_TELEMETRY_OPTOUT=1

run_serial() {
    local data=$1 expected=$2 rc=0
    shift 2
    env -u RETAIL_KKT_HOST -u RETAIL_KKT_PORT -u RETAIL_KKT_PASSWORD -u RETAIL_KKT_TAX_SYSTEM \
        -u RETAIL_KKT_SERIAL_PROTOCOL \
        RETAIL_REGISTER_DATA="$data" RETAIL_KKT_DRIVER=poscenter RETAIL_KKT_TRANSPORT=serial \
        RETAIL_KKT_COM_PORT=COM3 RETAIL_KKT_BAUD_RATE=115200 RETAIL_SQLITE_KEY_FILE="$work/missing-key" \
        "$@" "$dotnet" "$register" --kkt-status >"$work/out" 2>"$work/err" || rc=$?
    [[ $rc == 1 && ! -s $work/out ]]
    grep -Fxq "$expected" "$work/err"
}

windows_only='Драйвер ПОСЦЕНТР работает в Windows.'
run_serial "$work/not-created" "$windows_only"
[[ ! -e $work/not-created ]]

mkdir "$work/existing"
journal="$work/existing/poscenter-fiscal.db"
printf '%s' 'not a SQLite journal; must not be opened or changed' >"$journal"
chmod 000 "$journal"
before=$(stat -c '%i %s %x %y %z %a' "$journal")
run_serial "$work/existing" "$windows_only"
[[ $before == "$(stat -c '%i %s %x %y %z %a' "$journal")" ]]
[[ $(find "$work/existing" -mindepth 1 -maxdepth 1 -printf '%f\n') == 'poscenter-fiscal.db' ]]

run_serial "$work/not-created" 'В RETAIL_KKT_COM_PORT укажите имя локального порта от COM1 до COM256.' RETAIL_KKT_COM_PORT=
run_serial "$work/not-created" 'В RETAIL_KKT_BAUD_RATE укажите скорость: 2400, 4800, 9600, 19200, 38400, 57600 или 115200.' RETAIL_KKT_BAUD_RATE=6
run_serial "$work/not-created" 'Для serial уберите RETAIL_KKT_HOST и RETAIL_KKT_PORT.' RETAIL_KKT_HOST=192.0.2.10
run_serial "$work/not-created" 'В RETAIL_KKT_SERIAL_PROTOCOL укажите standard или kkt2.' RETAIL_KKT_SERIAL_PROTOCOL=auto
run_serial "$work/not-created" "$windows_only" RETAIL_KKT_SERIAL_PROTOCOL=kkt2
[[ ! -e $work/not-created ]]
echo 'PASS: serial CLI validates before connecting, reaches the Windows driver guard without needing a host or SQLite key, and neither opens nor creates a journal.'

partial_profile='Заданы параметры физической ККТ. Укажите RETAIL_KKT_DRIVER=poscenter или уберите параметры ККТ для эмулятора.'
run_serial "$work/no-driver" "$partial_profile" RETAIL_KKT_DRIVER=
run_serial "$work/explicit-emulator" "$partial_profile" RETAIL_KKT_DRIVER=emulator
[[ ! -e $work/no-driver && ! -e $work/explicit-emulator ]]
echo 'PASS: absent or emulator driver cannot substitute a journal for a hardware profile.'

env -u RETAIL_SQLITE_KEY_FILE -u RETAIL_SQLCIPHER_LIBRARY -u RETAIL_SQLCIPHER_SHA256 \
    -u RETAIL_KKT_TRANSPORT -u RETAIL_KKT_HOST -u RETAIL_KKT_PORT -u RETAIL_KKT_COM_PORT -u RETAIL_KKT_BAUD_RATE \
    -u RETAIL_KKT_SERIAL_PROTOCOL -u RETAIL_KKT_PASSWORD -u RETAIL_KKT_TAX_SYSTEM \
    RETAIL_REGISTER_DATA="$work/emulator" RETAIL_KKT_DRIVER=emulator \
    "$dotnet" "$register" --kkt-status >"$work/emulator.json"
python3 - "$work/emulator.json" <<'PYJSON'
import json, sys
with open(sys.argv[1]) as fp:
    status = json.load(fp)
assert status["CanOpenShift"] and status["OpenShift"] is None
assert "Storage" in status and "DeviceId" in status
assert "HardwareShiftOpen" not in status and "HardwareShiftNumber" not in status
PYJSON
[[ -f $work/emulator/fiscal-emulator.db ]]
echo 'PASS: existing emulator CLI still uses its journal and returns the original JSON shape.'
