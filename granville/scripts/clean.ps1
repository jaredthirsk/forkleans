#!/usr/bin/env pwsh
<#
.SYNOPSIS
Removes Granville build output without touching source or the NuGet cache by default.
#>
[CmdletBinding()]
param(
    [ValidateSet('Rpc', 'Samples', 'All')]
    [string] $Scope = 'All',
    [switch] $Artifacts,
    [switch] $NuGetCache,
    [switch] $DryRun,
    [switch] $Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path

$roots = switch ($Scope) {
    'Rpc' { @('src/Rpc', 'test/Rpc', 'granville/test/fork-exit-spike') }
    'Samples' { @('granville/samples/HelloRpc', 'granville/samples/Rpc') }
    'All' { @('src/Rpc', 'test/Rpc', 'granville/test/fork-exit-spike', 'granville/samples/HelloRpc', 'granville/samples/Rpc') }
}

$targets = [Collections.Generic.List[string]]::new()
foreach ($relativeRoot in $roots) {
    $root = Join-Path $repoRoot $relativeRoot
    if (-not (Test-Path -LiteralPath $root)) { continue }
    Get-ChildItem -LiteralPath $root -Directory -Recurse -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -in @('bin', 'obj', 'TestResults') } |
        ForEach-Object { $targets.Add($_.FullName) }
}
if ($Artifacts) {
    $targets.Add((Join-Path $repoRoot 'Artifacts/Release'))
}

$uniqueTargets = @($targets | Sort-Object -Unique)
if (-not $Force -and -not $DryRun -and $uniqueTargets.Count -gt 0) {
    $answer = Read-Host "Remove $($uniqueTargets.Count) build-output paths? [y/N]"
    if ($answer -notin @('y', 'Y', 'yes', 'YES')) { return }
}

foreach ($target in $uniqueTargets) {
    if ($DryRun) {
        Write-Host "Would remove $target"
    } elseif (Test-Path -LiteralPath $target) {
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}

if ($NuGetCache) {
    if ($DryRun) {
        Write-Host 'Would run: dotnet nuget locals all --clear'
    } else {
        & dotnet nuget locals all --clear
        if ($LASTEXITCODE -ne 0) { throw 'Failed to clear the NuGet cache.' }
    }
}

Write-Host "Clean completed ($($uniqueTargets.Count) paths)." -ForegroundColor Green
