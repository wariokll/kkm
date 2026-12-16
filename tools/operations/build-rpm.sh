#!/usr/bin/env bash
# Build packages, never install them or start services on the build host.
set -euo pipefail
version=${1:?Usage: build-rpm.sh VERSION DESTINATION [PUBLISHED_ROOT]}
dest=${2:?Missing destination}
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(~[0-9A-Za-z.]+)?$ ]] || {
    echo 'Use a version like 0.1.0 or 0.1.0~rc.1' >&2
    exit 1
}
command -v rpmbuild >/dev/null
here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf -- "$tmp"' EXIT
mkdir -p "$dest" "$tmp"/{BUILD,BUILDROOT,RPMS,SOURCES,SPECS,SRPMS}
export AVALONIA_TELEMETRY_OPTOUT=1

# Prepare all components before copying any result to the destination.
for app in Retail.Server Retail.Register.Desktop Retail.BackOffice.Desktop; do
    case "$app" in
        Retail.Server) pkg=retail-server; deps='glibc, libgcc, libstdc++, libicu, openssl-libs, zlib, krb5-libs, systemd' ;;
        Retail.Register.Desktop) pkg=retail-register; deps='glibc, libgcc, libstdc++, libicu, openssl-libs, zlib, libX11, libXext, libXrender, libICE, libSM, fontconfig' ;;
        Retail.BackOffice.Desktop) pkg=retail-backoffice; deps='glibc, libgcc, libstdc++, libicu, openssl-libs, zlib, libX11, libXext, libXrender, libICE, libSM, fontconfig' ;;
    esac
    package="$dest/$pkg-$version-1.x86_64.rpm"
    [[ ! -e "$package" && ! -L "$package" ]] || { echo "$package already exists" >&2; exit 1; }
    payload="$tmp/$pkg"
    output="$payload/opt/retail/$app"
    mkdir -p "$output"
    if (( $# >= 3 )); then
        [[ -d "$3/$app" && ! -L "$3/$app" ]] || { echo "Missing or linked publish directory for $app" >&2; exit 1; }
        cp -R -- "$3/$app/." "$output/"
    else
        dotnet publish "$root/src/$app/$app.csproj" -c Release -r linux-x64 --self-contained true -o "$output" \
            -p:DebugType=None -p:DebugSymbols=false
    fi
    [[ -f "$output/$app" && -x "$output/$app" ]] || { echo "No executable for $app" >&2; exit 1; }
    if [[ -n "$(find "$output" ! -type d ! -type f -print -quit)" ]]; then
        echo "Unexpected symlink or special file in $app" >&2
        exit 1
    fi
    files="/opt/retail/$app"
    if [[ "$app" == Retail.Server ]]; then
        for unit in retail-server.service retail-backup.service retail-backup.timer retail-monitor.service retail-monitor.timer; do
            install -Dm644 "$here/$unit" "$payload/usr/lib/systemd/system/$unit"
            files+=$'\n'"/usr/lib/systemd/system/$unit"
        done
        for command in retail_ops.py retail_update.py retail_wal.py retail_diagnostics.py retail_watch.py retail_register_update.py retail_restore_drill.py retail_register_readiness.py; do
            install -Dm644 "$here/$command" "$payload/opt/retail/tools/$command"
        done
        files+=$'\n''/opt/retail/tools'
    else
        mkdir -p "$payload/usr/share/applications"
        cat > "$payload/usr/share/applications/$pkg.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=$app
Exec=/opt/retail/$app/$app
Terminal=false
Categories=Office;
DESKTOP
        files+=$'\n'"/usr/share/applications/$pkg.desktop"
    fi

    tar -C "$payload" -czf "$tmp/SOURCES/$pkg.tar.gz" .
    spec="$tmp/SPECS/$pkg.spec"
    cat > "$spec" <<SPEC
%global debug_package %{nil}
%global _build_id_links none
%global __os_install_post %{nil}
Name: $pkg
Version: $version
Release: 1
Summary: Retail application $app (self-contained .NET)
License: LicenseRef-Retail-Project
BuildArch: x86_64
Source0: $pkg.tar.gz
AutoReqProv: no
Requires: $deps

%description
Retail application $app. Built and packaged without site configuration.

%install
install -d "%{buildroot}"
tar -xzf "%{SOURCE0}" --no-same-owner -C "%{buildroot}"

%files
%defattr(-,root,root,-)
$files
SPEC
    rpmbuild --define "_topdir $tmp" --target x86_64 -bb "$spec"
done
for rpm in "$tmp"/RPMS/x86_64/*.rpm; do
    # Exclusive creation also guards against a concurrent build.
    (set -o noclobber; cat "$rpm" > "$dest/$(basename "$rpm")")
done
