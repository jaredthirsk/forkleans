#!/usr/bin/env pwsh
<#
.SYNOPSIS
Publishes the prepared Granville.Rpc packages to nuget.org.

.DESCRIPTION
This script deliberately does not obtain or store credentials. Supply the NuGet API key
with -ApiKey or the NUGET_API_KEY environment variable when a human is ready to publish.
Run pack.ps1 first; this script refuses an incomplete package set and never builds packages.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string] $ApiKey = $env:NUGET_API_KEY,
    [string] $PackagePath = '',
    [string] $Source = 'https://api.nuget.org/v3/index.json',
    [switch] $SkipDuplicate
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if ([string]::IsNullOrWhiteSpace($PackagePath)) {
    $PackagePath = Join-Path $repoRoot 'Artifacts/Release'
} elseif (-not [IO.Path]::IsPathRooted($PackagePath)) {
    $PackagePath = Join-Path $repoRoot $PackagePath
}

if ([string]::IsNullOrWhiteSpace($ApiKey) -and -not $WhatIfPreference) {
    throw 'An API key is required. Pass -ApiKey or set NUGET_API_KEY; no package was pushed.'
}

$expectedPackages = @(
    'Granville.Rpc.Sdk',
    'Granville.Rpc.Abstractions',
    'Granville.Rpc.Client',
    'Granville.Rpc.Server',
    'Granville.Rpc.Security',
    'Granville.Rpc.Transport.LiteNetLib',
    'Granville.Rpc.Transport.Ruffles'
)
$packages = @(Get-ChildItem -LiteralPath $PackagePath -Filter 'Granville.Rpc.*.nupkg' -File |
    Where-Object { $_.Name -notlike '*.symbols.nupkg' } |
    Sort-Object Name)

if ($packages.Count -ne $expectedPackages.Count) {
    throw "Expected $($expectedPackages.Count) prepared Granville.Rpc packages in $PackagePath; found $($packages.Count). Run granville/scripts/pack.ps1 first."
}

$actualNames = @($packages | ForEach-Object { $_.BaseName -replace '\.\d+\.\d+\.\d+\.\d+$', '' })
$missing = @($expectedPackages | Where-Object { $actualNames -notcontains $_ })
if ($missing.Count -gt 0) {
    throw "Prepared package set is missing: $($missing -join ', ')."
}

$pushArguments = @('--api-key', $ApiKey, '--source', $Source, '--no-symbols')
if ($SkipDuplicate) {
    $pushArguments += '--skip-duplicate'
}

foreach ($package in $packages) {
    if ($PSCmdlet.ShouldProcess($package.Name, "push to $Source")) {
        Write-Host "Pushing $($package.Name) to $Source..." -ForegroundColor Cyan
        & dotnet nuget push $package.FullName @pushArguments
        if ($LASTEXITCODE -ne 0) {
            throw "Push failed for $($package.Name) with exit code ${LASTEXITCODE}."
        }
    } else {
        Write-Host "Would push $($package.Name) to $Source." -ForegroundColor DarkGray
    }
}

Write-Host "Published $($packages.Count) Granville.Rpc packages." -ForegroundColor Green
