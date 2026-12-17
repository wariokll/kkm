#!/usr/bin/env bash
# Isolated Linux smoke. Never connects to an existing database or endpoint.
set +x
set -euo pipefail
umask 077
export AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
server_dll="$PWD/src/Retail.Server/bin/Release/net10.0/Retail.Server.dll"
if [[ $# -gt 1 || ( $# -eq 1 && $1 != --bind-pin && $1 != --bind-sessions ) ]]; then
  printf 'Usage: %s [--bind-pin|--bind-sessions]\n' "$0" >&2
  exit 2
fi
bind_pin=${1:-}
for variable in $(compgen -e RetailRegisterTls__) $(compgen -e KKM_PIN_UI_MTLS_); do
  unset "$variable"
done

for tool in dotnet openssl initdb pg_ctl createdb; do command -v "$tool" >/dev/null; done
case "$(uname -m)" in
  x86_64) rid=linux-x64 ;;
  aarch64) rid=linux-arm64 ;;
  *) printf 'Use Linux x64 or arm64 for the smoke.\n' >&2; exit 1 ;;
esac
artifact_args=()
if [[ -n ${KKM_MTLS_SMOKE_ARTIFACTS_ROOT:-} ]]; then
  artifact_root=$(realpath -m -- "$KKM_MTLS_SMOKE_ARTIFACTS_ROOT")
  artifact_args=(--artifacts-path "$artifact_root")
  server_dll="$artifact_root/bin/Retail.Server/release/Retail.Server.dll"
fi
dotnet build src/Retail.Server -c Release -m:1 -p:UseSharedCompilation=false "${artifact_args[@]}"
dotnet build tests/Retail.Register.Desktop.Tests -c Release -m:1 -p:UseSharedCompilation=false \
  -r "$rid" --self-contained false -p:RegisterPinLive=true "${artifact_args[@]}"

work=$(mktemp -d)
server_pid=
stop_server() {
  if [[ -n "$server_pid" ]]; then
    kill "$server_pid" 2>/dev/null || true
    wait "$server_pid" 2>/dev/null || true
    server_pid=
  fi
}
cleanup() {
  stop_server
  if [[ -f "$work/data/postmaster.pid" ]]; then
    pg_ctl -D "$work/data" -m fast stop >/dev/null 2>&1 || true
  fi
  rm -rf -- "$work"
}
trap cleanup EXIT

# Override these distinct loopback ports when they are already in use.
pg_port=${KKM_MTLS_SMOKE_POSTGRES_PORT:-55466}
export JournalPort=${KKM_MTLS_SMOKE_ADMIN_PORT:-5086}
export RetailRegisterTls__Port=${KKM_MTLS_SMOKE_REGISTER_PORT:-5446}
for port in "$pg_port" "$JournalPort" "$RetailRegisterTls__Port"; do
  [[ $port =~ ^[1-9][0-9]{0,4}$ && $port -le 65535 ]]
  if (: >"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then
    printf 'Refusing to use existing listener on port %s.\n' "$port" >&2
    exit 1
  fi
done
[[ "$pg_port" != "$JournalPort" && "$pg_port" != "$RetailRegisterTls__Port" && "$JournalPort" != "$RetailRegisterTls__Port" ]]

db_password=$(openssl rand -hex 18)
printf '%s\n' "$db_password" >"$work/db-password"
pg_share=()
if [[ -n ${KKM_MTLS_SMOKE_POSTGRES_SHARE:-} ]]; then pg_share=(-L "$KKM_MTLS_SMOKE_POSTGRES_SHARE"); fi
initdb -D "$work/data" "${pg_share[@]}" --locale=C --encoding=UTF8 \
  --username=kkm_mtls_fixture --auth=scram-sha-256 --pwfile="$work/db-password" >"$work/init.log"
if ! pg_ctl -D "$work/data" -l "$work/postgres.log" -o "-h 127.0.0.1 -c unix_socket_directories='' -p $pg_port" -w start; then
  cat "$work/postgres.log" >&2
  exit 1
fi
(unset PGHOSTADDR PGSERVICE PGSERVICEFILE PGOPTIONS PGDATABASE PGSSLMODE PGTARGETSESSIONATTRS
 PGPASSWORD="$db_password" createdb -h 127.0.0.1 -p "$pg_port" -U kkm_mtls_fixture kkm_mtls)
export ConnectionStrings__Journal="Host=127.0.0.1;Port=$pg_port;Database=kkm_mtls;Username=kkm_mtls_fixture;Password=$db_password"

export KKM_FIXTURE_PFX_PASSWORD="$(openssl rand -hex 19)"
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -noenc -days 1 -sha256 \
  -subj '/CN=KKM one-time TLS smoke root' -addext 'basicConstraints=critical,CA:TRUE,pathlen:0' \
  -addext 'keyUsage=critical,keyCertSign,cRLSign' -keyout "$work/root.key" -out "$work/root.crt"
printf '%s\n' 'basicConstraints=critical,CA:FALSE' 'keyUsage=critical,digitalSignature' \
  'extendedKeyUsage=serverAuth' 'subjectAltName=DNS:localhost' >"$work/server.ext"
printf '%s\n' 'basicConstraints=critical,CA:FALSE' 'keyUsage=critical,digitalSignature' \
  'extendedKeyUsage=clientAuth' >"$work/client.ext"
issue() {
  local name=$1 extensions=$2
  openssl req -new -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -noenc \
    -subj "/CN=KKM smoke $name" -keyout "$work/$name.key" -out "$work/$name.csr"
  openssl x509 -req -days 1 -sha256 -in "$work/$name.csr" -CA "$work/root.crt" -CAkey "$work/root.key" \
    -CAcreateserial -extfile "$work/$extensions.ext" -out "$work/$name.crt"
  openssl pkcs12 -export -in "$work/$name.crt" -inkey "$work/$name.key" \
    -passout env:KKM_FIXTURE_PFX_PASSWORD -out "$work/$name.pfx"
}
issue server server
issue allowed client
issue unlisted client

export RetailAdmin__Login=mtls_smoke_admin
export RetailAdmin__Password="$(openssl rand -hex 16)"
export RetailRegisterPin__Pepper="$(openssl rand -hex 32)"
export RetailRegisterTls__Enabled=true RetailRegisterTls__ListenAddress=127.0.0.1
export RetailRegisterTls__ServerCertificatePath="$work/server.pfx"
export RetailRegisterTls__ServerCertificatePassword="$KKM_FIXTURE_PFX_PASSWORD"
fingerprint() { openssl x509 -in "$work/$1.crt" -outform DER | openssl dgst -sha256 -r | cut -d' ' -f1; }
if [[ -n "$bind_pin" ]]; then
  issue renewal client
  issue second client
  export KKM_PIN_UI_MTLS_BOUND_REGISTER_ID=7a9117e3-7d12-4aa2-8ed3-7a8b8e3fcdf3
  export KKM_PIN_UI_MTLS_SECOND_REGISTER_ID=e7270610-3e6e-4046-8108-09c85443ea3e
  export KKM_PIN_UI_MTLS_BLOCKED_REGISTER_ID=5e42ff20-212d-4ad3-baf2-1797c91e7cfb
  export KKM_PIN_UI_MTLS_RENEWAL_PATH="$work/renewal.pfx" KKM_PIN_UI_MTLS_SECOND_PATH="$work/second.pfx"
  export RetailRegisterTls__BindPinToRegister=true
  if [[ "$bind_pin" == --bind-sessions ]]; then
    export RetailRegisterTls__BindRegisterSessionsToCertificate=true
    export KKM_PIN_UI_MTLS_SESSION_BINDING=true
    export KKM_PIN_UI_MTLS_SAVE_BOUND_FIXTURE="$work/strict-session-fixture"
  fi
  export RetailRegisterTls__PinBindings__0__RegisterId="$KKM_PIN_UI_MTLS_BOUND_REGISTER_ID"
  export RetailRegisterTls__PinBindings__0__ClientSha256__0="$(fingerprint allowed)"
  export RetailRegisterTls__PinBindings__0__ClientSha256__1="$(fingerprint renewal)"
  export RetailRegisterTls__PinBindings__1__RegisterId="$KKM_PIN_UI_MTLS_SECOND_REGISTER_ID"
  export RetailRegisterTls__PinBindings__1__ClientSha256__0="$(fingerprint second)"
  export RetailRegisterTls__PinBindings__2__RegisterId="$KKM_PIN_UI_MTLS_BLOCKED_REGISTER_ID"
  export RetailRegisterTls__PinBindings__2__Blocked=true
else
  export RetailRegisterTls__AllowedClientSha256__0="$(fingerprint allowed)"
fi

start_server() {
  (
    # A developer's appsettings or ambient integration credentials must not reach this server.
    for variable in $(compgen -e); do
      case "$variable" in
        PATH|DOTNET_ROOT|JournalPort|ConnectionStrings__Journal|RetailAdmin__Login|RetailAdmin__Password|RetailRegisterPin__Pepper|RetailRegisterTls__*) ;;
        *) unset "$variable" ;;
      esac
    done
    export HOME="$work" DOTNET_EnableDiagnostics=0
    cd "$work"
    exec dotnet "$server_dll"
  ) >"$work/server.log" 2>&1 &
  server_pid=$!
  local ready=false
  for attempt in {1..100}; do
    kill -0 "$server_pid" 2>/dev/null || break
    if (: >"/dev/tcp/127.0.0.1/$JournalPort") 2>/dev/null; then ready=true; break; fi
    sleep .2
  done
  if [[ $ready != true ]]; then cat "$work/server.log" >&2; return 1; fi
}

run_smoke() {
  # Process-only trust root for this smoke. The name on the certificate is still checked.
  SSL_CERT_FILE="$work/root.crt" KKM_PIN_UI_LIVE=disposable-loopback KKM_PIN_UI_MTLS_PORT="$RetailRegisterTls__Port" \
    RETAIL_REGISTER_CLIENT_CERTIFICATE_PATH="$work/$1.pfx" RETAIL_REGISTER_CLIENT_CERTIFICATE_PASSWORD="$KKM_FIXTURE_PFX_PASSWORD" \
    KKM_PIN_UI_MTLS_UNLISTED_CERTIFICATE_PATH="$work/unlisted.pfx" \
    dotnet test tests/Retail.Register.Desktop.Tests -c Release -r "$rid" --no-build -p:RegisterPinLive=true "${artifact_args[@]}" \
      --filter 'FullyQualifiedName~LocalPinLoginAndManagerConfirmation'
}

start_server
run_smoke allowed
if [[ "$bind_pin" == --bind-sessions ]]; then
  printf '\nChecking that disabling the optional flag does not unbind already issued sessions or tickets.\n'
  stop_server
  unset RetailRegisterTls__BindRegisterSessionsToCertificate KKM_PIN_UI_MTLS_SESSION_BINDING KKM_PIN_UI_MTLS_SAVE_BOUND_FIXTURE
  export KKM_PIN_UI_MTLS_BOUND_DOWNGRADE_FIXTURE="$work/strict-session-fixture"
  start_server
  run_smoke allowed
  unset KKM_PIN_UI_MTLS_BOUND_DOWNGRADE_FIXTURE
  export RetailRegisterTls__BindRegisterSessionsToCertificate=true
fi
if [[ -n "$bind_pin" ]]; then
  printf '\nRestarting on the same PostgreSQL database after removing only the old fingerprint.\n'
  stop_server
  unset RetailRegisterTls__PinBindings__0__ClientSha256__0
  export KKM_PIN_UI_MTLS_RETIRED_PATH="$work/allowed.pfx"
  start_server
  run_smoke renewal
fi
