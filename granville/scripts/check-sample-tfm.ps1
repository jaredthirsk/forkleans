#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Fails fast if any sample project consuming Granville.Rpc.* packages targets a TFM below net10.0.

.DESCRIPTION
    Since the fork exit (OpenSpec change exit-orleans-fork), Granville.Rpc.* assemblies are
    net10.0-only in BOTH flavors (stock Microsoft.Orleans.* deps and UseGranvilleOrleans=true
    Granville.Orleans.* deps). Regenerating the local feed deletes the previous packages first,
    so any sample project still targeting net8.0/net9.0 is left unable to restore (NU1202) —
    the exact failure WP-R validation-2 finding G1 proved for the Shooter.

    This script makes that constraint executable instead of prose: run it before deleting or
    repacking Granville.Rpc.* packages. It scans every .csproj under granville/samples/ that
    references a Granville.Rpc.* package and fails if its TargetFramework(s) are below net10.0.

    WP-K (ROADMAP 3.3) bumps the samples to net10.0 when it repoints them; retire this guard
    (and its call sites in build-granville-rpc-packages.ps1 / build-all-granville.ps1) there.

.EXAMPLE
    ./check-sample-tfm.ps1
    Exits 0 if all Granville.Rpc-consuming samples target net10.0+, 1 otherwise.
#>
param()

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$samplesDir = Join-Path $repoRoot "granville/samples"

if (-not (Test-Path $samplesDir)) {
    Write-Host "check-sample-tfm: no samples directory found; nothing to check." -ForegroundColor Gray
    exit 0
}

$offenders = @()
foreach ($csproj in Get-ChildItem $samplesDir -Recurse -Filter *.csproj) {
    $content = Get-Content $csproj.FullName -Raw
    if ($content -notmatch 'PackageReference\s+Include="Granville\.Rpc') { continue }

    # Collect TFMs from both singular and plural forms.
    $tfms = @()
    foreach ($m in [regex]::Matches($content, '<TargetFramework>([^<]+)</TargetFramework>')) {
        $tfms += $m.Groups[1].Value.Trim()
    }
    foreach ($m in [regex]::Matches($content, '<TargetFrameworks>([^<]+)</TargetFrameworks>')) {
        $tfms += ($m.Groups[1].Value -split ';' | ForEach-Object { $_.Trim() })
    }

    foreach ($tfm in $tfms) {
        if ($tfm -match '^net(\d+)\.\d+' -and [int]$Matches[1] -lt 10) {
            $relative = [System.IO.Path]::GetRelativePath($repoRoot, $csproj.FullName)
            $offenders += "  $tfm  $relative"
        }
    }
}

if ($offenders.Count -gt 0) {
    Write-Host "check-sample-tfm: FAIL — sample projects consume Granville.Rpc.* but target below net10.0:" -ForegroundColor Red
    $offenders | Sort-Object -Unique | ForEach-Object { Write-Host $_ -ForegroundColor Red }
    Write-Host ""
    Write-Host "Since the fork exit (exit-orleans-fork), Granville.Rpc.* packages are net10.0-only." -ForegroundColor Yellow
    Write-Host "Repacking would delete the feed packages these projects restore against and replace" -ForegroundColor Yellow
    Write-Host "them with packages they cannot restore (NU1202). Either bump these projects to" -ForegroundColor Yellow
    Write-Host "net10.0 (WP-K / ROADMAP 3.3 scope) or, if you accept breaking the sample restore," -ForegroundColor Yellow
    Write-Host "re-run with -SkipSampleTfmCheck." -ForegroundColor Yellow
    exit 1
}

Write-Host "check-sample-tfm: OK — all Granville.Rpc-consuming samples target net10.0+." -ForegroundColor Green
exit 0
