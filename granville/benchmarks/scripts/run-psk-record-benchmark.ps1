#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Runs the PSK record hot-path benchmark with allocation diagnostics.
#>
[CmdletBinding()]
param(
    [switch] $Quick,
    [string] $OutputPath = '../results/psk-record'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$projectPath = Join-Path $PSScriptRoot '../src/Granville.Rpc.Security.Benchmarks/Granville.Rpc.Security.Benchmarks.csproj'
$outputRoot = Join-Path $PSScriptRoot $OutputPath
$timestamp = Get-Date -Format 'yyyyMMdd_HHmmss'
$artifactsPath = Join-Path $outputRoot "BenchmarkDotNet.Artifacts_$timestamp"

New-Item -ItemType Directory -Path $outputRoot -Force | Out-Null
$outputRoot = (Resolve-Path -LiteralPath $outputRoot).Path
$artifactsPath = Join-Path $outputRoot "BenchmarkDotNet.Artifacts_$timestamp"

Write-Host 'Building the Granville RPC PSK record benchmark...' -ForegroundColor Cyan
& dotnet build $projectPath -c Release --nologo
if ($LASTEXITCODE -ne 0) {
    throw "Benchmark build failed with exit code $LASTEXITCODE."
}

$benchmarkArguments = @(
    '--filter', '*PskRecordBenchmark*',
    '--artifacts', $artifactsPath,
    '--exporters', 'markdown', 'csv', 'json'
)
if ($Quick) {
    $benchmarkArguments += @('--job', 'short')
}

Write-Host "Running PSK record benchmark; artifacts: $artifactsPath" -ForegroundColor Cyan
& dotnet run --project $projectPath -c Release --no-build --no-restore -- @benchmarkArguments
if ($LASTEXITCODE -ne 0) {
    throw "Benchmark run failed with exit code $LASTEXITCODE."
}

# BenchmarkDotNet 0.14 can return zero even when its generated child project failed to build.
# Require two populated rows so this script cannot report an empty/NA run as a success.
$reportFiles = @(Get-ChildItem -LiteralPath (Join-Path $artifactsPath 'results') -Filter '*PskRecordBenchmark-report.csv')
if ($reportFiles.Count -ne 1) {
    throw "Expected one PSK record CSV report; found $($reportFiles.Count)."
}

$results = @(Import-Csv -LiteralPath $reportFiles[0].FullName)
if ($results.Count -ne 2 -or @($results | Where-Object { -not $_.Mean -or $_.Mean -eq 'NA' }).Count -ne 0) {
    throw 'BenchmarkDotNet did not emit two completed PSK record measurements.'
}

Write-Host "PSK record benchmark completed: $artifactsPath" -ForegroundColor Green
