[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateRange(0, 999)]
    [int] $Stage,

    [switch] $Preview
)

$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$portableSdk = Join-Path $repository '.local/dotnet/dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $portableSdk -PathType Leaf) { $portableSdk } else { 'dotnet' }
$env:AVALONIA_TELEMETRY_OPTOUT = '1'
$artifactRoot = Join-Path $repository 'artifacts'
$stageName = if ($Preview) { "stage-$Stage-preview" } else { "stage-$Stage" }
$stageDirectory = Join-Path $artifactRoot "$stageName/win-x64"
$buildDirectory = Join-Path $artifactRoot ('.publish-' + [Guid]::NewGuid().ToString('N'))
$applications = @('Retail.Register.Desktop', 'Retail.Server', 'Retail.BackOffice.Desktop')

New-Item -ItemType Directory -Path $buildDirectory -Force | Out-Null
Push-Location -LiteralPath $repository
try {
    foreach ($application in $applications) {
        $project = "src/$application/$application.csproj"
        $output = Join-Path $buildDirectory $application
        & $dotnet publish $project -c Release -r win-x64 --self-contained true -o $output `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
            -p:DebugType=None -p:DebugSymbols=false
        if ($LASTEXITCODE -ne 0) {
            throw "Could not publish $application."
        }
        if (-not (Test-Path -LiteralPath (Join-Path $output "$application.exe") -PathType Leaf)) {
            throw "The publish output is missing $application.exe."
        }
    }

    New-Item -ItemType Directory -Path $stageDirectory -Force | Out-Null
    foreach ($application in $applications) {
        $file = "$application.exe"
        Copy-Item -LiteralPath (Join-Path $buildDirectory "$application/$file") `
            -Destination (Join-Path $stageDirectory $file) -Force
    }

    Get-ChildItem -LiteralPath $stageDirectory -Filter '*.exe' -File | Select-Object Name, Length, FullName
}
finally {
    Pop-Location
    $resolved = (Resolve-Path -LiteralPath $buildDirectory).ProviderPath
    $artifactPrefix = (Resolve-Path -LiteralPath $artifactRoot).ProviderPath + [IO.Path]::DirectorySeparatorChar
    if ($resolved -eq $buildDirectory -and $resolved.StartsWith($artifactPrefix + '.publish-')) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
