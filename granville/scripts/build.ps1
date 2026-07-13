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
