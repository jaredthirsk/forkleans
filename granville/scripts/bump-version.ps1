#!/usr/bin/env pwsh
<#
.SYNOPSIS
Bumps the fourth Granville package component or starts a new Orleans version line.
#>
[CmdletBinding()]
param(
    [ValidatePattern('^$|^\d+\.\d+\.\d+\.\d+$')]
    [string] $NewVersion = '',
    [switch] $DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$rootProps = Join-Path $repoRoot 'Directory.Build.props'
$rpcProps = Join-Path $repoRoot 'src/Rpc/Directory.Build.props'
$dependencyProps = Join-Path $repoRoot 'granville/Granville.Rpc.Dependencies.props'
$revisionFile = Join-Path $repoRoot 'granville/current-revision.txt'

function Get-Value([string] $Path, [string] $Name) {
    $match = [regex]::Match((Get-Content -LiteralPath $Path -Raw), "<$Name\b[^>]*>([^<]+)</$Name>")
    if (-not $match.Success) { throw "Could not find <$Name> in $Path." }
    $match.Groups[1].Value
}

function Set-Value([string] $Path, [string] $Name, [string] $Value) {
    $content = Get-Content -LiteralPath $Path -Raw
    $pattern = "(<$Name\b[^>]*>)[^<]+(</$Name>)"
    if ([regex]::Matches($content, $pattern).Count -ne 1) {
        throw "Expected exactly one <$Name> in $Path."
    }
    $updated = [regex]::Replace($content, $pattern, { param($m) $m.Groups[1].Value + $Value + $m.Groups[2].Value }, 1)
    Set-Content -LiteralPath $Path -Value $updated -NoNewline -Encoding utf8
}

$prefix = Get-Value $rootProps 'VersionPrefix'
$revision = [int](Get-Value $rootProps 'GranvilleRevision')
$currentVersion = "$prefix.$revision"

if ($NewVersion) {
    $parts = $NewVersion.Split('.')
    $newPrefix = $parts[0..2] -join '.'
    $newRevision = [int]$parts[3]
} else {
    $newPrefix = $prefix
    $newRevision = $revision + 1
    $NewVersion = "$newPrefix.$newRevision"
}

Write-Host "$currentVersion -> $NewVersion" -ForegroundColor Cyan
if ($DryRun) { return }

foreach ($path in @($rootProps, $rpcProps)) {
    Set-Value $path 'VersionPrefix' $newPrefix
    Set-Value $path 'GranvilleRevision' $newRevision.ToString()
    Set-Value $path 'AssemblyVersion' "$($newPrefix.Split('.')[0]).0.0.0"
}
Set-Value $dependencyProps 'GranvilleRpcOrleansVersion' $newPrefix
Set-Content -LiteralPath $revisionFile -Value $newRevision -NoNewline -Encoding utf8

foreach ($sampleProps in @(
    (Join-Path $repoRoot 'granville/samples/HelloRpc/Directory.Packages.props'),
    (Join-Path $repoRoot 'granville/samples/Rpc/Directory.Packages.props')
)) {
    $content = Get-Content -LiteralPath $sampleProps -Raw
    $content = [regex]::Replace($content, '(Include="Granville\.Rpc\.[^"]+" Version=")[^"]+(" />)', "`${1}$NewVersion`${2}")
    Set-Content -LiteralPath $sampleProps -Value $content -NoNewline -Encoding utf8
}

Write-Host 'Version files updated. Run granville/scripts/pack.ps1 to regenerate the feed.' -ForegroundColor Green
