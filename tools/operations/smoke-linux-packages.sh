#!/usr/bin/env bash
# Extract and run the emulator from a trusted build, without installing on the host.
set -euo pipefail
version=${1:?Usage: smoke-linux-packages.sh VERSION ARTIFACTS [deb|rpm]}
artifacts="$(cd "${2:?Missing artifacts directory}" && pwd)"
format=${3:-deb}
server_smoke=${RETAIL_PACKAGE_SERVER_SMOKE:-0}
[[ "$server_smoke" == 0 || "$server_smoke" == 1 ]] || { echo 'RETAIL_PACKAGE_SERVER_SMOKE must be 0 or 1' >&2; exit 1; }
[[ -z ${RETAIL_PACKAGE_TOUCH_TESTS:-} || "$server_smoke" == 1 ]] ||
    { echo 'Touch checkout requires RETAIL_PACKAGE_SERVER_SMOKE=1' >&2; exit 1; }
[[ -z ${RETAIL_PACKAGE_TOUCH_SCENARIO:-} || -n ${RETAIL_PACKAGE_TOUCH_TESTS:-} ]] ||
    { echo 'Touch scenario requires RETAIL_PACKAGE_TOUCH_TESTS' >&2; exit 1; }
[[ "$version" =~ ^[0-9][0-9a-zA-Z.+~-]*$ ]] || { echo 'Invalid version' >&2; exit 1; }
[[ "$format" == deb || "$format" == rpm ]] || { echo 'Format must be deb or rpm' >&2; exit 1; }
tmp="$(mktemp -d)"
trap 'rm -rf -- "$tmp"' EXIT
root="$tmp/root"
mkdir -p "$root"
for pkg in retail-server retail-register retail-backoffice; do
    if [[ "$format" == deb ]]; then
        archive="$artifacts/${pkg}_${version}_amd64.deb"
        [[ "$(dpkg-deb --field "$archive" Package)" == "$pkg" ]]
        [[ "$(dpkg-deb --field "$archive" Version)" == "$version" ]]
        [[ "$(dpkg-deb --field "$archive" Architecture)" == amd64 ]]
        dpkg-deb --extract "$archive" "$root"
    else
        archive="$artifacts/$pkg-$version-1.x86_64.rpm"
        [[ "$(rpm -qp --queryformat '%{NAME} %{VERSION} %{ARCH}' "$archive")" == "$pkg $version x86_64" ]]
        (cd "$root"; rpm2cpio "$archive" | cpio --extract --make-directories --quiet --no-absolute-filenames)
    fi
done
for app in Retail.Server Retail.Register.Desktop Retail.BackOffice.Desktop; do
    [[ -x "$root/opt/retail/$app/$app" && -f "$root/opt/retail/$app/$app.deps.json" ]]
done
for unit in retail-server.service retail-backup.service retail-backup.timer retail-monitor.service retail-monitor.timer; do
    [[ -s "$root/usr/lib/systemd/system/$unit" ]]
done
for pkg in retail-register retail-backoffice; do
    [[ -s "$root/usr/share/applications/$pkg.desktop" ]]
done
for command in retail_ops.py retail_update.py retail_wal.py retail_diagnostics.py retail_watch.py retail_register_update.py retail_restore_drill.py retail_register_readiness.py; do
    [[ -s "$root/opt/retail/tools/$command" ]]
done
# The bundled runtime and SQLite must actually start. With a fresh directory
# the virtual shift must be closed; no fiscal network connection is attempted.
mkdir -p "$tmp/home"
env -i HOME="$tmp/home" PATH=/usr/bin:/bin RETAIL_KKT_DRIVER=emulator RETAIL_REGISTER_DATA="$tmp/register" \
    timeout 20s "$root/opt/retail/Retail.Register.Desktop/Retail.Register.Desktop" --kkt-status > "$tmp/kkt.json"
python3 - "$tmp/kkt.json" <<'PY'
import json
import sys
from pathlib import Path
data = json.loads(Path(sys.argv[1]).read_text())
assert isinstance(data, dict) and "OpenShift" in data and data["OpenShift"] is None, data
PY
if [[ "$server_smoke" == 1 ]]; then
    touch_args=()
    if [[ -n ${RETAIL_PACKAGE_TOUCH_TESTS:-} ]]; then
        touch_args+=("$RETAIL_PACKAGE_TOUCH_TESTS" "${RETAIL_PACKAGE_TOUCH_SCENARIO:-sale}")
    fi
    bash "$(dirname "${BASH_SOURCE[0]}")/smoke-linux-server.sh" \
        "$root/opt/retail/Retail.Server/Retail.Server" "${touch_args[@]}"
    printf 'PASS %s: packages extracted; server passed HTTP/2 readiness and shutdown; register emulator shift closed\n' "$format"
else
    printf 'PASS %s: all packages extracted; register emulator started with closed shift\n' "$format"
fi
