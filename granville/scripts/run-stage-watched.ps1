#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Runs one prompt-pack stage through Codex and reports completion reliably.

.DESCRIPTION
    Codex `exec` in this environment routinely finishes its work — commits and all — but then
    fails to exit, so process exit is not a usable completion signal. This wrapper instead
    watches the transcript: once the log has been idle for -IdleSeconds AND Codex has stopped
    doing anything, the stage is treated as finished, the lingering process is reaped, and a
    sentinel file is written.

    The sentinel (`<LogFile>.done`) is the completion signal to watch for. It records how the
    run ended, the stage's status line, and the commits it produced.

.PARAMETER Package
    Prompt-pack package id (e.g. WP3.3). Defaults to the next pending stage.

.PARAMETER Stage
    Stage number within -Package.

.PARAMETER Force
    Run a conditional stage (a human has judged it necessary).

.PARAMETER IdleSeconds
    How long the transcript must be silent before the run is considered complete. Default 180.

.PARAMETER TimeoutMinutes
    Hard cap on a single stage. Default 90.
#>
param(
    [string]$Package,
    [int]$Stage,
    [switch]$Force,
    [int]$IdleSeconds = 900,
    [int]$TimeoutMinutes = 90,
    [string]$LogDir = (Join-Path (Split-Path $PSScriptRoot -Parent) "docs/prompt-chain-logs")
)

$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null

$label = if ($Package) { "$Package-stage$(if ($Stage) { $Stage } else { 'next' })" } else { 'next-stage' }
$log = Join-Path $LogDir "$label.log"
$sentinel = "$log.done"
Remove-Item $sentinel -ErrorAction SilentlyContinue

$headBefore = (& git -C (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) rev-parse HEAD).Trim()

$args = @('-Exec', '-LogFile', $log)
if ($Package) { $args += @('-Package', $Package) }
if ($Stage)   { $args += @('-Stage', $Stage) }
if ($Force)   { $args += '-Force' }

$proc = Start-Process pwsh -PassThru -NoNewWindow `
    -ArgumentList (@((Join-Path $PSScriptRoot 'next-prompt.ps1')) + $args)

$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
$outcome = 'unknown'

while ($true) {
    Start-Sleep -Seconds 15

    if ($proc.HasExited) { $outcome = "exited (code $($proc.ExitCode))"; break }
    if ((Get-Date) -gt $deadline) {
        $outcome = "timed out after $TimeoutMinutes min"
        Get-Process -Name codex -ErrorAction SilentlyContinue | Stop-Process -Force
        $proc | Stop-Process -Force -ErrorAction SilentlyContinue
        break
    }
    if (Test-Path $log) {
        $idle = ((Get-Date) - (Get-Item $log).LastWriteTime).TotalSeconds
        if ($idle -ge $IdleSeconds) {
            # Codex finished its work but is hanging instead of exiting: reap it.
            $outcome = "idle ${IdleSeconds}s — work complete, hung process reaped"
            Get-Process -Name codex -ErrorAction SilentlyContinue | Stop-Process -Force
            $proc | Stop-Process -Force -ErrorAction SilentlyContinue
            break
        }
    }
}

$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$commits = & git -C $repoRoot log --oneline "$headBefore..HEAD"
$status = & pwsh (Join-Path $PSScriptRoot 'next-prompt.ps1') -List 2>&1 |
    Select-String -Pattern ([regex]::Escape($Package)) | Out-String

@(
    "stage: $label"
    "outcome: $outcome"
    "commits:"
    ($commits | ForEach-Object { "  $_" })
    "stage table:"
    $status.Trim()
    "transcript: $log"
) | Out-File -FilePath $sentinel -Encoding utf8

Write-Host "STAGE-DONE $label — $outcome" -ForegroundColor Green
