#!/usr/bin/env pwsh
<#[.SYNOPSIS
Builds Granville packages, prepares the local feed, and runs HelloRpc.

This is intentionally the only command a newcomer needs after cloning the repository.
#>
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "../..")).Path
$sampleRoot = Join-Path $repoRoot "granville/samples/HelloRpc"
$artifacts = Join-Path $repoRoot "Artifacts/Release"
$bootstrapTemp = Join-Path ([IO.Path]::GetTempPath()) "granville-bootstrap-$([Guid]::NewGuid().ToString('N'))"
$env:NUGET_PACKAGES = Join-Path $bootstrapTemp "packages"
$env:NUGET_HTTP_CACHE_PATH = Join-Path $bootstrapTemp "http-cache"
$env:NUGET_PLUGINS_CACHE_PATH = Join-Path $bootstrapTemp "plugins-cache"

# The repository NuGet.config references Artifacts/Release during restore. A truly fresh clone
# has no ignored Artifacts directory yet, so create the source before the first build. Keep this
# feed in the repository: the manual HelloRpc commands use it after bootstrap exits.
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null

function Invoke-Checked {
    param([string]$FilePath, [hashtable]$Parameters)
    & $FilePath @Parameters
    if ($LASTEXITCODE -ne 0) {
        throw "$FilePath failed with exit code $LASTEXITCODE."
    }
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "The .NET 10 SDK is required. Install it from https://dotnet.microsoft.com/download/dotnet/10.0."
}
$dotnetVersion = (& dotnet --version).Trim()
if ([int]($dotnetVersion -split '\.')[0] -lt 10) {
    throw "HelloRpc requires the .NET 10 SDK; found $dotnetVersion."
}

Push-Location $repoRoot
$server = $null
$logDirectory = Join-Path ([IO.Path]::GetTempPath()) "granville-hellorpc-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
try {
    Write-Host "[1/4] Building Granville packages..." -ForegroundColor Cyan
    Invoke-Checked -FilePath (Join-Path $PSScriptRoot "build-all-granville.ps1") -Parameters @{
        Configuration = $Configuration
        SkipSample = $true
        SkipShims = $true
        SkipSampleTfmCheck = $true
        SkipOrleansSolutionBuild = $true
        # A clean clone has no source outputs to remove; skipping the legacy recursive source
        # scan avoids an expensive first-run walk while preserving the package build itself.
        SkipClean = $true
        # Packages remain in Artifacts/Release, the persistent feed referenced by HelloRpc's
        # checked-in nuget.config. A temporary feed would disappear before manual fallback runs.
        SetupLocalFeed = $false
    }

    Write-Host "[2/4] Building HelloRpc..." -ForegroundColor Cyan
    & dotnet build (Join-Path $sampleRoot "HelloRpc.sln") --configuration $Configuration
    if ($LASTEXITCODE -ne 0) { throw "dotnet build HelloRpc failed with exit code $LASTEXITCODE." }

    Write-Host "[3/4] Running the server and client..." -ForegroundColor Cyan
    # The sample is intentionally self-terminating so this command never leaves a server behind.
    # Keep the window short: once the client has printed its result, the bootstrap should return
    # promptly while still allowing a slow first-run client to connect.
    $server = Start-Process -FilePath "dotnet" -WorkingDirectory $repoRoot -PassThru `
        -RedirectStandardOutput (Join-Path $logDirectory "server.out.log") `
        -RedirectStandardError (Join-Path $logDirectory "server.err.log") `
        -ArgumentList @(
            "run", "--no-build", "--configuration", $Configuration,
            "--project", (Join-Path $sampleRoot "HelloRpc.Server/HelloRpc.Server.csproj"),
            "--", "--exit-after-ms", "5000"
        )
    Start-Sleep -Seconds 2
    if ($server.HasExited) {
        throw "HelloRpc server exited before the client started.`n$(Get-Content (Join-Path $logDirectory 'server.err.log') -Raw)"
    }

    $clientOutput = & dotnet run --no-build --configuration $Configuration `
        --project (Join-Path $sampleRoot "HelloRpc.Client/HelloRpc.Client.csproj") 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "HelloRpc client failed:`n$($clientOutput -join [Environment]::NewLine)"
    }
    $clientOutput | Write-Host
    $server.WaitForExit(10000) | Out-Null
    if (-not $server.HasExited) {
        throw "HelloRpc server did not complete its clean shutdown window."
    }

    Write-Host "[4/4] HelloRpc completed successfully." -ForegroundColor Green
    Write-Host "`nFront-door sample notes:" -ForegroundColor Yellow
    Get-Content (Join-Path $sampleRoot "README.md") | Write-Host
}
finally {
    if ($server -and -not $server.HasExited) {
        # The sample's timed shutdown is the normal path. This is only a failure cleanup guard.
        Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue
    }
    Pop-Location
}
