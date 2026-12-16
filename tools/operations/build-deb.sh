#!/usr/bin/env bash
# Build packages, never install or restart a service on the build host.
set -euo pipefail
version=${1:?Usage: build-deb.sh VERSION DESTINATION [PUBLISHED_ROOT]}
dest=${2:?Missing destination}
[[ "$version" =~ ^[0-9][0-9a-zA-Z.+~-]*$ ]] || { echo "Invalid version" >&2; exit 1; }
here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$dest"
export AVALONIA_TELEMETRY_OPTOUT=1
for app in Retail.Server Retail.Register.Desktop Retail.BackOffice.Desktop; do
    project="$root/src/$app/$app.csproj"
    if [[ "$app" == Retail.BackOffice.Desktop && ! -f "$project" && ! -d "${3:-}/$app" ]]; then
        continue
    fi
    case "$app" in
        Retail.Server) pkg=retail-server; deps="libc6, libicu-dev, libssl3, zlib1g, libstdc++6, libgssapi-krb5-2" ;;
        Retail.Register.Desktop) pkg=retail-register; deps="libc6, libicu-dev, libssl3, zlib1g, libstdc++6, libx11-6, libfontconfig1, libice6, libsm6, libxrender1" ;;
        Retail.BackOffice.Desktop) pkg=retail-backoffice; deps="libc6, libicu-dev, libssl3, zlib1g, libstdc++6, libx11-6, libfontconfig1, libice6, libsm6, libxrender1" ;;
    esac
    folder="$work/$pkg"
    output="$folder/opt/retail/$app"
    package="$dest/${pkg}_${version}_amd64.deb"
    [[ ! -e "$package" ]] || { echo "$package already exists" >&2; exit 1; }
    mkdir -p "$output" "$folder/DEBIAN"
    if (( $# >= 3 )); then
        cp -R "$3/$app/." "$output/"
    else
        dotnet publish "$project" -c Release -r linux-x64 --self-contained true -o "$output" \
            -p:DebugType=None -p:DebugSymbols=false
    fi
    [[ -x "$output/$app" ]] || { echo "No executable for $app" >&2; exit 1; }
    if [[ -n "$(find "$output" -type l -print -quit)" ]]; then
        echo "Unexpected symlink in publish output" >&2; exit 1
    fi
    cat > "$folder/DEBIAN/control" <<EOF
Package: $pkg
Version: $version
Architecture: amd64
Maintainer: Retail team
Depends: $deps
Description: Retail application $app (self-contained .NET)
EOF
    if [[ "$app" == Retail.Server ]]; then
        for unit in retail-server.service retail-backup.service retail-backup.timer retail-monitor.service retail-monitor.timer; do
            install -Dm644 "$here/$unit" "$folder/usr/lib/systemd/system/$unit"
        done
        for command in retail_ops.py retail_update.py retail_wal.py retail_diagnostics.py retail_watch.py retail_register_update.py retail_restore_drill.py retail_register_readiness.py; do
            install -Dm644 "$here/$command" "$folder/opt/retail/tools/$command"
        done
    else
        mkdir -p "$folder/usr/share/applications"
        cat > "$folder/usr/share/applications/$pkg.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=$app
Exec=/opt/retail/$app/$app
Terminal=false
Categories=Office;
EOF
    fi
    dpkg-deb --root-owner-group --build "$folder" "$package"
done
