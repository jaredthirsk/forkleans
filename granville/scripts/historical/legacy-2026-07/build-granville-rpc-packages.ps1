#!/usr/bin/env pwsh
# Build and package Granville.Rpc packages
param(
    [string]$Configuration = "Release",
    [string]$OutputPath = ".\Artifacts\Release",
    [string]$PackageVersion = "",
    [switch]$UseGranvilleOrleans = $false,
    [switch]$SkipClean = $false,
    [switch]$SkipSampleTfmCheck = $false
)

Write-Host "Building Granville.Rpc packages..." -ForegroundColor Green

if ([string]::IsNullOrWhiteSpace($PackageVersion)) {
    $buildPropsPath = Join-Path $PSScriptRoot "../../Directory.Build.props"
    $content = Get-Content $buildPropsPath -Raw
    $versionPrefix = [regex]::Match($content, '<VersionPrefix[^>]*>([0-9]+\.[0-9]+\.[0-9]+)</VersionPrefix>').Groups[1].Value
    $revision = [regex]::Match($content, '<GranvilleRevision[^>]*>([0-9]+)</GranvilleRevision>').Groups[1].Value
    if ($versionPrefix -and $revision) {
        $PackageVersion = "$versionPrefix.$revision"
    } else {
        throw "Could not determine Granville package version from Directory.Build.props."
    }
}
Write-Host "Package version: $PackageVersion" -ForegroundColor Cyan
Write-Host "Orleans flavor: $(if ($UseGranvilleOrleans) { 'Granville fork' } else { 'stock Microsoft.Orleans' })" -ForegroundColor Cyan

# Guard (WP2.1b validation-2 G1): Granville.Rpc.* assets are net10.0-only since the fork exit,
# and this script deletes the existing feed packages below — repacking while a sample still
# targets net8.0/net9.0 leaves that sample unable to restore (NU1202). Fail before deleting.
# WP3.3 retires this guard when it bumps the samples to net10.0.
if (-not $SkipSampleTfmCheck) {
    & "$PSScriptRoot/check-sample-tfm.ps1"
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Sample TFM check failed — refusing to delete/repack Granville.Rpc.* feed packages. Re-run with -SkipSampleTfmCheck to override."
        exit 1
    }
}

# Create output directory
if (!(Test-Path $OutputPath)) {
    New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null
}

# Clean only Granville.Rpc.* packages from output directory to preserve other packages
if (-not $SkipClean) {
    Write-Host "Cleaning existing Granville.Rpc packages..." -ForegroundColor Yellow
    Remove-Item "$OutputPath\Granville.Rpc.*.nupkg" -Force -ErrorAction SilentlyContinue
} else {
    Write-Host "Skipping cleanup of existing Granville.Rpc packages" -ForegroundColor Cyan
}

# RPC projects to build and package
$rpcProjects = @(
    "src\Rpc\Orleans.Rpc.Abstractions\Orleans.Rpc.Abstractions.csproj",
    "src\Rpc\Orleans.Rpc.Client\Orleans.Rpc.Client.csproj",
    "src\Rpc\Orleans.Rpc.Server\Orleans.Rpc.Server.csproj",
    "src\Rpc\Orleans.Rpc.Sdk\Orleans.Rpc.Sdk.csproj",
    "src\Rpc\Orleans.Rpc.Transport.LiteNetLib\Orleans.Rpc.Transport.LiteNetLib.csproj",
    "src\Rpc\Orleans.Rpc.Transport.Ruffles\Orleans.Rpc.Transport.Ruffles.csproj",
    "src\Rpc\Orleans.Rpc.Security\Orleans.Rpc.Security.csproj"
)

# Build and pack each project
foreach ($project in $rpcProjects) {
    Write-Host "`nBuilding and packing $project..." -ForegroundColor Cyan

    # Build the project with BuildAsGranville to ensure Orleans dependencies get -granville-shim suffix.
    # UseGranvilleOrleans=true selects the Granville.Orleans.* package references (fork pipeline);
    # since the fork exit (exit-orleans-fork) the default build uses stock Microsoft.Orleans.*.
    $buildProperties = @("-p:BuildAsGranville=true", "-p:GranvilleForkPackageVersion=$PackageVersion")
    if ($UseGranvilleOrleans) { $buildProperties += "-p:UseGranvilleOrleans=true" }
    dotnet build $project -c $Configuration @buildProperties
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Build failed for $project"
        exit 1
    }

    # Pack the project with BuildAsGranville to ensure Orleans dependencies get -granville-shim suffix
    $packProperties = @("-p:BuildAsGranville=true", "-p:GranvilleForkPackageVersion=$PackageVersion")
    if ($UseGranvilleOrleans) { $packProperties += "-p:UseGranvilleOrleans=true" }
    dotnet pack $project -c $Configuration -o $OutputPath --no-build @packProperties
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Pack failed for $project"
        exit 1
    }
}

Write-Host "`nGranville.Rpc packages built successfully!" -ForegroundColor Green
Write-Host "Packages are in: $OutputPath" -ForegroundColor Yellow

# List the packages
Write-Host "`nPackages created:" -ForegroundColor Cyan
Get-ChildItem $OutputPath -Filter "*.nupkg" | ForEach-Object {
    Write-Host "  $($_.Name)" -ForegroundColor Gray
}
