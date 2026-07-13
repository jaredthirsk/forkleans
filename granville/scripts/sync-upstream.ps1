#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Updates and validates Granville RPC against a stock Orleans release.

.DESCRIPTION
    Granville RPC exited the Orleans source fork in WP2.1b. This command therefore updates a
    NuGet dependency pin; it never configures an upstream remote, fetches tags, merges source,
    creates a git tag, or pushes anything.

    Unless -VerifyOnly is supplied, the command updates the shared RPC dependency pin and the
    Granville version line. It then runs the fork-exit runtime canary, builds every project under
    src/Rpc plus every supported test project under test/Rpc, verifies the resolved Orleans package
    versions, and runs both xUnit projects plus the executable client/server integration harness.

    Historical diagnostic executables are outside the supported test tree.

.PARAMETER OrleansVersion
    Exact stable three-part Microsoft.Orleans.* package version to pin.

.PARAMETER GranvilleRevision
    Fourth Granville version component. Reset to 1 for a new Orleans version line.

.PARAMETER MicrosoftExtensionsVersion
    Optional Microsoft.Extensions version override. Supply this when a new Orleans release raises
    its dependency lower bound; otherwise the existing scoped RPC value is retained.

.PARAMETER Configuration
    Build/test configuration. Defaults to Release.

.PARAMETER VerifyOnly
    Validate the repository's existing pins without editing any files.

.PARAMETER NoRestore
    Pass --no-restore to the canary and builds. Use only after restoring the target package graph.

.EXAMPLE
    ./granville/scripts/sync-upstream.ps1 -OrleansVersion 10.2.1 -GranvilleRevision 1

.EXAMPLE
    ./granville/scripts/sync-upstream.ps1 -OrleansVersion 10.2.1 -VerifyOnly -Configuration Debug
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $OrleansVersion,

    [ValidateRange(1, [int]::MaxValue)]
    [int] $GranvilleRevision = 1,

    [ValidatePattern('^$|^\d+\.\d+\.\d+$')]
    [string] $MicrosoftExtensionsVersion = '',

    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',

    [switch] $VerifyOnly,
    [switch] $NoRestore
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$localPackageSource = Join-Path $repoRoot 'Artifacts/Release'
$dependencyProps = Join-Path $repoRoot 'granville/Granville.Rpc.Dependencies.props'
$rootBuildProps = Join-Path $repoRoot 'Directory.Build.props'
$rpcBuildProps = Join-Path $repoRoot 'src/Rpc/Directory.Build.props'
$revisionFile = Join-Path $repoRoot 'granville/current-revision.txt'
$helloPackageProps = Join-Path $repoRoot 'granville/samples/HelloRpc/Directory.Packages.props'
$shooterPackageProps = Join-Path $repoRoot 'granville/samples/Rpc/Directory.Packages.props'
$canaryProject = Join-Path $repoRoot 'granville/test/fork-exit-spike/ForkExitSpike.csproj'
$integrationHarness = Join-Path $repoRoot 'test/Rpc/test-rpc.ps1'

function Invoke-NativeChecked {
    param(
        [Parameter(Mandatory)]
        [string] $Command,
        [Parameter(Mandatory)]
        [string[]] $Arguments
    )

    Write-Host "> $Command $($Arguments -join ' ')" -ForegroundColor DarkGray
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed with exit code ${LASTEXITCODE}: $Command $($Arguments -join ' ')"
    }
}

function Get-XmlElementValue {
    param(
        [Parameter(Mandatory)] [string] $Path,
        [Parameter(Mandatory)] [string] $ElementName
    )

    $content = Get-Content -LiteralPath $Path -Raw
    $pattern = "<$([regex]::Escape($ElementName))\b[^>]*>([^<]*)</$([regex]::Escape($ElementName))>"
    $matches = [regex]::Matches($content, $pattern)
    if ($matches.Count -ne 1) {
        throw "Expected exactly one <$ElementName> in $Path; found $($matches.Count)."
    }

    return $matches[0].Groups[1].Value
}

function Set-XmlElementValue {
    param(
        [Parameter(Mandatory)] [string] $Path,
        [Parameter(Mandatory)] [string] $ElementName,
        [Parameter(Mandatory)] [string] $Value
    )

    $content = Get-Content -LiteralPath $Path -Raw
    $escapedName = [regex]::Escape($ElementName)
    $pattern = "(<$escapedName\b[^>]*>)[^<]*(</$escapedName>)"
    $matches = [regex]::Matches($content, $pattern)
    if ($matches.Count -ne 1) {
        throw "Expected exactly one <$ElementName> in $Path; found $($matches.Count)."
    }

    $updated = [regex]::Replace(
        $content,
        $pattern,
        { param($match) $match.Groups[1].Value + $Value + $match.Groups[2].Value },
        1)
    Set-Content -LiteralPath $Path -Value $updated -NoNewline -Encoding utf8
}

function Assert-VersionState {
    $expectedRevision = $GranvilleRevision.ToString()
    $expectedAssemblyVersion = "$($OrleansVersion.Split('.')[0]).0.0.0"
    $checks = @(
        @($dependencyProps, 'GranvilleRpcOrleansVersion', $OrleansVersion),
        @($rootBuildProps, 'VersionPrefix', $OrleansVersion),
        @($rootBuildProps, 'GranvilleRevision', $expectedRevision),
        @($rootBuildProps, 'AssemblyVersion', $expectedAssemblyVersion),
        @($rpcBuildProps, 'VersionPrefix', $OrleansVersion),
        @($rpcBuildProps, 'GranvilleRevision', $expectedRevision),
        @($rpcBuildProps, 'AssemblyVersion', $expectedAssemblyVersion)
    )

    foreach ($check in $checks) {
        $actual = Get-XmlElementValue -Path $check[0] -ElementName $check[1]
        if ($actual -ne $check[2]) {
            throw "Version state mismatch in $($check[0]): <$($check[1])> is '$actual', expected '$($check[2])'."
        }
    }

    $actualRevision = (Get-Content -LiteralPath $revisionFile -Raw).Trim()
    if ($actualRevision -ne $expectedRevision) {
        throw "Version state mismatch in ${revisionFile}: '$actualRevision', expected '$expectedRevision'."
    }

    if ($MicrosoftExtensionsVersion) {
        $actualExtensions = Get-XmlElementValue -Path $dependencyProps -ElementName 'GranvilleRpcMicrosoftExtensionsVersion'
        if ($actualExtensions -ne $MicrosoftExtensionsVersion) {
            throw "Microsoft.Extensions pin is '$actualExtensions', expected '$MicrosoftExtensionsVersion'."
        }
    }
}

function Assert-ResolvedOrleansVersions {
    param(
        [Parameter(Mandatory)]
        [System.IO.FileInfo[]] $Projects
    )

    $assetFiles = @($Projects |
        ForEach-Object { Get-Item -LiteralPath (Join-Path $_.DirectoryName 'obj/project.assets.json') } |
        Sort-Object FullName -Unique)
    if ($assetFiles.Count -eq 0) {
        throw 'No RPC project.assets.json files were produced; package-resolution verification could not run.'
    }

    $resolvedCount = 0
    $mismatches = [System.Collections.Generic.List[string]]::new()
    foreach ($assetFile in $assetFiles) {
        $assets = Get-Content -LiteralPath $assetFile.FullName -Raw | ConvertFrom-Json
        foreach ($library in $assets.libraries.PSObject.Properties.Name) {
            if ($library -notmatch '^Microsoft\.Orleans\.[^/]+/(.+)$') {
                continue
            }

            $resolvedCount++
            if ($Matches[1] -ne $OrleansVersion) {
                $relativePath = [System.IO.Path]::GetRelativePath($repoRoot, $assetFile.FullName)
                $mismatches.Add("$relativePath -> $library")
            }
        }
    }

    if ($resolvedCount -eq 0) {
        throw 'No Microsoft.Orleans.* libraries were found in the scoped RPC assets files.'
    }

    if ($mismatches.Count -gt 0) {
        throw "Scoped RPC projects resolved Orleans versions other than ${OrleansVersion}:`n$($mismatches -join "`n")"
    }

    Write-Host "Verified $resolvedCount Microsoft.Orleans.* asset entries at $OrleansVersion." -ForegroundColor Green
}

# --show-current prints nothing on a detached HEAD, so guard before calling .Trim() on it.
$branch = (& git -C $repoRoot branch --show-current)
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($branch)) {
    throw 'Could not determine the current git branch (detached HEAD?). Check out a dedicated Orleans dependency-upgrade branch first.'
}
$branch = $branch.Trim()
if ($branch -in @('main', 'master')) {
    throw "Refusing to run on '$branch'. Create a dedicated Orleans dependency-upgrade branch first."
}

# NuGet.config always includes the ignored repository-local feed. A fresh checkout has no
# Artifacts directory yet, but dependency verification does not require local packages.
New-Item -ItemType Directory -Path $localPackageSource -Force | Out-Null

if (-not $VerifyOnly) {
    Write-Host "Updating Granville RPC to stock Orleans $OrleansVersion..." -ForegroundColor Cyan
    Set-XmlElementValue -Path $dependencyProps -ElementName 'GranvilleRpcOrleansVersion' -Value $OrleansVersion
    if ($MicrosoftExtensionsVersion) {
        Set-XmlElementValue -Path $dependencyProps -ElementName 'GranvilleRpcMicrosoftExtensionsVersion' -Value $MicrosoftExtensionsVersion
    }

    $assemblyVersion = "$($OrleansVersion.Split('.')[0]).0.0.0"
    foreach ($path in @($rootBuildProps, $rpcBuildProps)) {
        Set-XmlElementValue -Path $path -ElementName 'AssemblyVersion' -Value $assemblyVersion
        Set-XmlElementValue -Path $path -ElementName 'VersionPrefix' -Value $OrleansVersion
        Set-XmlElementValue -Path $path -ElementName 'GranvilleRevision' -Value $GranvilleRevision.ToString()
    }
    Set-Content -LiteralPath $revisionFile -Value $GranvilleRevision -Encoding utf8

    foreach ($sampleProps in @($helloPackageProps, $shooterPackageProps)) {
        $granvilleVersion = "$OrleansVersion.$GranvilleRevision"
        $content = Get-Content -LiteralPath $sampleProps -Raw
        $content = [regex]::Replace(
            $content,
            '(Include="Granville\.Rpc\.[^"]+" Version=")[^"]+(" />)',
            "`${1}$granvilleVersion`${2}")
        Set-Content -LiteralPath $sampleProps -Value $content -NoNewline -Encoding utf8
    }
} else {
    Write-Host 'VerifyOnly: repository files will not be edited.' -ForegroundColor Yellow
}

Assert-VersionState

$restoreArgument = if ($NoRestore) { @('--no-restore') } else { @() }

Write-Host "`nGate 1/4: fork-exit runtime canary" -ForegroundColor Cyan
$canaryArguments = @(
    'run', '--project', $canaryProject,
    '-f', 'net10.0', '-c', $Configuration,
    '--no-launch-profile', "-p:OrleansVersion=$OrleansVersion"
) + $restoreArgument
Invoke-NativeChecked -Command 'dotnet' -Arguments $canaryArguments

Write-Host "`nGate 2/4: build RPC source and test projects" -ForegroundColor Cyan
$sourceProjects = @(Get-ChildItem -Path (Join-Path $repoRoot 'src/Rpc') -Filter *.csproj -File -Recurse)
$allTestProjects = @(
    Get-ChildItem -Path (Join-Path $repoRoot 'test/Rpc') -Filter *.csproj -File -Recurse |
        Where-Object { $_.FullName -notmatch '[/\\]historical[/\\]' } |
        Sort-Object FullName
)
$testProjects = @($allTestProjects)
$xunitTestProjects = @($testProjects | Where-Object { $_.Name -like '*.Tests.csproj' })
if ($testProjects.Count -eq 0 -or $xunitTestProjects.Count -eq 0) {
    throw 'No supported RPC test projects were found.'
}
$projects = @(($sourceProjects + $testProjects) | Sort-Object FullName -Unique)
foreach ($project in $projects) {
    $buildArguments = @('build', $project.FullName, '-c', $Configuration, '--nologo') + $restoreArgument
    Invoke-NativeChecked -Command 'dotnet' -Arguments $buildArguments
}

Write-Host "`nGate 3/4: exact Orleans package resolution" -ForegroundColor Cyan
Assert-ResolvedOrleansVersions -Projects $projects

Write-Host "`nGate 4/4: RPC automated tests" -ForegroundColor Cyan
foreach ($testProject in $xunitTestProjects) {
    Invoke-NativeChecked -Command 'dotnet' -Arguments @(
        'test', $testProject.FullName, '-c', $Configuration,
        '--no-build', '--no-restore', '--nologo',
        '--logger', 'console;verbosity=minimal'
    )
}
Invoke-NativeChecked -Command 'pwsh' -Arguments @(
    $integrationHarness, '-Configuration', $Configuration, '-NoBuild')

$granvilleVersion = "$OrleansVersion.$GranvilleRevision"
Write-Host "`nAll Orleans dependency-sync gates passed for Granville $granvilleVersion." -ForegroundColor Green
Write-Host 'No tag was created. Review and commit the branch, then follow the checklist:' -ForegroundColor Yellow
Write-Host '  granville/docs/ORLEANS-RELEASE-SYNC-CHECKLIST.md'
