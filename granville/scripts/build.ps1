#!/usr/bin/env pwsh
<#
.SYNOPSIS
Builds Granville RPC, its supported tests, and optionally the samples or upstream Orleans.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',
    [switch] $SkipTests,
    [switch] $Samples,
    [switch] $UpstreamOrleans,
    [switch] $NoRestore
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$restoreArgument = if ($NoRestore) { @('--no-restore') } else { @() }

# NuGet.config always includes the ignored repository-local feed, which is absent in a fresh
# checkout. Also keep the canonical build usable in managed environments where the default user
# cache is mounted read-only, without overriding a cache explicitly selected by the caller.
New-Item -ItemType Directory -Path (Join-Path $repoRoot 'Artifacts/Release') -Force | Out-Null
if (-not $env:NUGET_PACKAGES) {
    $defaultPackages = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget/packages'
    $probe = Join-Path $defaultPackages ".granville-write-probe-$([Guid]::NewGuid().ToString('N'))"
    $defaultCacheWritable = try {
        [IO.File]::WriteAllText($probe, '')
        [IO.File]::Delete($probe)
        $true
    }
    catch {
        $false
    }

    if (-not $defaultCacheWritable) {
        $cacheRoot = Join-Path $repoRoot 'Artifacts/NuGetCache'
        $env:NUGET_PACKAGES = Join-Path $cacheRoot 'packages'
        $env:NUGET_HTTP_CACHE_PATH = Join-Path $cacheRoot 'http-cache'
        $env:NUGET_PLUGINS_CACHE_PATH = Join-Path $cacheRoot 'plugins-cache'
        Write-Host "Default NuGet cache is not writable; using $cacheRoot" -ForegroundColor Yellow
    }
}

function Invoke-DotNet {
    param([Parameter(Mandatory)][string[]] $Arguments)
    Write-Host "> dotnet $($Arguments -join ' ')" -ForegroundColor DarkGray
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet failed with exit code ${LASTEXITCODE}: $($Arguments -join ' ')"
    }
}

$projects = @(
    Get-ChildItem -LiteralPath (Join-Path $repoRoot 'src/Rpc') -Filter *.csproj -File -Recurse |
        Where-Object { $_.FullName -notmatch '[/\\]test[/\\]' } |
        Sort-Object FullName
)

if (-not $SkipTests) {
    $projects += @(
        Get-ChildItem -LiteralPath (Join-Path $repoRoot 'test/Rpc') -Filter *.csproj -File -Recurse |
            Where-Object { $_.FullName -notmatch '[/\\]historical[/\\]' } |
            Sort-Object FullName
    )
}

foreach ($project in $projects) {
    Invoke-DotNet -Arguments (@('build', $project.FullName, '-c', $Configuration, '--nologo') + $restoreArgument)
}

if ($Samples) {
    # Samples deliberately consume the packaged public surface. Regenerate the local feed from the
    # projects built above so this advertised entry point also works in a fresh checkout.
    Write-Host 'Packing Granville RPC for package-referenced samples...' -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot 'pack.ps1') `
        -Configuration $Configuration `
        -NoRestore `
        -NoBuild

    Invoke-DotNet -Arguments (@('build', (Join-Path $repoRoot 'granville/samples/HelloRpc/HelloRpc.sln'), '-c', $Configuration, '--nologo') + $restoreArgument)
    Invoke-DotNet -Arguments (@('build', (Join-Path $repoRoot 'granville/samples/Rpc/GranvilleSamples.sln'), '-c', $Configuration, '--nologo') + $restoreArgument)
}

if ($UpstreamOrleans) {
    Write-Warning 'Upstream verification disables NuGet audit so inherited advisory debt does not mask compile compatibility.'
    Invoke-DotNet -Arguments (@(
        'build', (Join-Path $repoRoot 'Orleans.sln'), '-c', $Configuration, '--nologo',
        '-p:NuGetAudit=false'
    ) + $restoreArgument)
}

Write-Host 'Granville build completed successfully.' -ForegroundColor Green
