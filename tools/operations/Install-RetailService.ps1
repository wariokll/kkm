#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$ServerExe,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ServerSha256,
    [Parameter(Mandatory)][string]$WinSW,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$WinSWSha256,
    [Parameter(Mandatory)][string]$SettingsJson
)
# First installation only. Explicit service start after checking local settings.
$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Windows only' }
$root = Join-Path $env:ProgramFiles 'RetailServer'
$wrapper = Join-Path $root 'RetailService.exe'
if ((Test-Path -LiteralPath $root) -or (Get-Service -Name 'RetailServer' -ErrorAction SilentlyContinue)) {
    throw 'Existing installation or service; use the documented maintenance procedure.'
}
$config = Get-Content -LiteralPath $SettingsJson -Encoding UTF8 -Raw | ConvertFrom-Json
if (-not $config.ConnectionStrings.Journal) { throw 'Missing ConnectionStrings.Journal' }
if (-not $PSCmdlet.ShouldProcess($root, 'Install RetailServer as an automatic LocalService service')) { return }
New-Item -ItemType Directory -Path $root | Out-Null
# SIDs: Administrators, LocalSystem, LocalService. Config and service executables
# are read-only to the service; only logs are writable.
& icacls.exe $root '/inheritance:r' '/grant:r' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' '*S-1-5-19:(OI)(CI)RX'
if ($LASTEXITCODE -ne 0) { throw 'Unable to protect service directory' }
$logDir = Join-Path $root 'logs'
New-Item -ItemType Directory -Path $logDir | Out-Null
& icacls.exe $logDir '/grant:r' '*S-1-5-19:(OI)(CI)M'
if ($LASTEXITCODE -ne 0) { throw 'Unable to protect logs' }
$target = Join-Path $root 'Retail.Server.exe'
Copy-Item -LiteralPath $WinSW -Destination $wrapper
Copy-Item -LiteralPath $ServerExe -Destination $target
if ((Get-FileHash -LiteralPath $wrapper -Algorithm SHA256).Hash -ne $WinSWSha256 -or
    (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $ServerSha256) {
    throw 'Binary checksums differ; no service installed.'
}
Copy-Item -LiteralPath $SettingsJson -Destination (Join-Path $root 'appsettings.Production.json')
@'
<service>
  <id>RetailServer</id>
  <name>Retail Server</name>
  <description>Inventory and register gRPC service</description>
  <executable>%BASE%\Retail.Server.exe</executable>
  <workingdirectory>%BASE%</workingdirectory>
  <env name="ASPNETCORE_ENVIRONMENT" value="Production"/>
  <env name="DOTNET_ENVIRONMENT" value="Production"/>
  <startmode>Automatic</startmode>
  <onfailure action="restart" delay="15 sec"/>
  <onfailure action="restart" delay="60 sec"/>
  <onfailure action="none"/>
  <logpath>%BASE%\logs</logpath>
  <log mode="roll-by-size"><sizeThreshold>10240</sizeThreshold><keepFiles>5</keepFiles></log>
  <serviceaccount><domain>NT AUTHORITY</domain><user>LocalService</user></serviceaccount>
</service>
'@ | Set-Content -LiteralPath (Join-Path $root 'RetailService.xml') -Encoding UTF8
& $wrapper install
if ($LASTEXITCODE -ne 0) { throw 'Service registration failed' }
$service = Get-CimInstance Win32_Service -Filter "Name='RetailServer'"
if ($service.StartName -ne 'NT AUTHORITY\LocalService') {
    Set-Service -Name RetailServer -StartupType Disabled
    throw 'Unexpected service account; startup disabled.'
}
Write-Output 'Installed. Verify settings and PostgreSQL before Start-Service RetailServer.'
