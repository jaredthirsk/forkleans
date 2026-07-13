#!/usr/bin/env pwsh
<#
.SYNOPSIS
Builds the stock-Orleans Granville.Rpc package graph and validates the produced packages.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',
    [string] $OutputPath = '',
    [switch] $NoRestore,
    [switch] $NoBuild,
    [switch] $KeepExisting
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$expectedAuthors = 'Granville RPC Contributors'
$expectedProjectUrl = 'https://github.com/jaredthirsk/forkleans'
$expectedRepositoryUrl = $expectedProjectUrl
$expectedLicense = 'MIT'
$requiredTags = @('Granville', 'RPC', 'Orleans')
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $repoRoot 'Artifacts/Release'
} elseif (-not [IO.Path]::IsPathRooted($OutputPath)) {
    $OutputPath = Join-Path $repoRoot $OutputPath
}
New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null

if (-not $KeepExisting) {
    Remove-Item (Join-Path $OutputPath 'Granville.Rpc.*.nupkg') -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $OutputPath 'Granville.Rpc.*.snupkg') -Force -ErrorAction SilentlyContinue
}

$projects = @(
    'src/Rpc/Orleans.Rpc.Sdk/Orleans.Rpc.Sdk.csproj',
    'src/Rpc/Orleans.Rpc.Abstractions/Orleans.Rpc.Abstractions.csproj',
    'src/Rpc/Orleans.Rpc.Client/Orleans.Rpc.Client.csproj',
    'src/Rpc/Orleans.Rpc.Server/Orleans.Rpc.Server.csproj',
    'src/Rpc/Orleans.Rpc.Security/Orleans.Rpc.Security.csproj',
    'src/Rpc/Orleans.Rpc.Transport.LiteNetLib/Orleans.Rpc.Transport.LiteNetLib.csproj',
    'src/Rpc/Orleans.Rpc.Transport.Ruffles/Orleans.Rpc.Transport.Ruffles.csproj'
)
$restoreArgument = if ($NoRestore) { @('--no-restore') } else { @() }
$buildArgument = if ($NoBuild) { @('--no-build') } else { @() }

foreach ($relativeProject in $projects) {
    $project = Join-Path $repoRoot $relativeProject
    $arguments = @('pack', $project, '-c', $Configuration, '-o', $OutputPath, '--nologo') +
        $restoreArgument + $buildArgument
    Write-Host "> dotnet $($arguments -join ' ')" -ForegroundColor DarkGray
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Packing failed for $relativeProject with exit code ${LASTEXITCODE}."
    }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$packages = @(Get-ChildItem -LiteralPath $OutputPath -Filter 'Granville.Rpc.*.nupkg' -File)
if ($packages.Count -ne $projects.Count) {
    throw "Expected $($projects.Count) Granville.Rpc packages, found $($packages.Count) in $OutputPath."
}

foreach ($package in $packages) {
    if ($package.Name -match '-stock|-granville-shim') {
        throw "Retired package suffix found: $($package.Name)"
    }

    $archive = [IO.Compression.ZipFile]::OpenRead($package.FullName)
    try {
        $entryNames = @($archive.Entries | ForEach-Object FullName)
        $invalidLibAsset = $entryNames | Where-Object { $_ -like 'lib/*' -and $_ -notlike 'lib/net10.0/*' }
        if ($invalidLibAsset) {
            throw "$($package.Name) contains a non-net10.0 library asset: $($invalidLibAsset -join ', ')"
        }

        $nuspecEntry = $archive.Entries | Where-Object { $_.FullName -like '*.nuspec' } | Select-Object -First 1
        if (-not $nuspecEntry) { throw "$($package.Name) has no nuspec." }
        $reader = [IO.StreamReader]::new($nuspecEntry.Open())
        try { $nuspec = $reader.ReadToEnd() } finally { $reader.Dispose() }
        if ($nuspec -match 'Granville\.Orleans|granville-shim|-stock') {
            throw "$($package.Name) contains a retired fork dependency or suffix."
        }

        $nuspecDocument = [xml]$nuspec
        $metadata = $nuspecDocument.package.metadata
        if ([string]$metadata.authors -ne $expectedAuthors) {
            throw "$($package.Name) has authors '$($metadata.authors)', expected '$expectedAuthors'."
        }
        if ([string]$metadata.projectUrl -ne $expectedProjectUrl) {
            throw "$($package.Name) has project URL '$($metadata.projectUrl)', expected '$expectedProjectUrl'."
        }
        if ([string]$metadata.repository.url -ne $expectedRepositoryUrl) {
            throw "$($package.Name) has repository URL '$($metadata.repository.url)', expected '$expectedRepositoryUrl'."
        }
        $license = [string]$metadata.license.InnerText
        if ($license -ne $expectedLicense) {
            throw "$($package.Name) has license '$license', expected '$expectedLicense'."
        }
        if ([string]::IsNullOrWhiteSpace([string]$metadata.description)) {
            throw "$($package.Name) has no package description."
        }
        $packageTags = @([string]$metadata.tags -split '\s+')
        foreach ($requiredTag in $requiredTags) {
            if ($packageTags -notcontains $requiredTag) {
                throw "$($package.Name) is missing required package tag '$requiredTag'."
            }
        }
        if ([string]$metadata.readme -ne 'README.md' -or $entryNames -cnotcontains 'README.md') {
            throw "$($package.Name) does not declare and contain README.md."
        }
    }
    finally {
        $archive.Dispose()
    }
}

Write-Host "Validated $($packages.Count) packages in $OutputPath." -ForegroundColor Green
