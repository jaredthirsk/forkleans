#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Drives the AI-PROMPTS-2026-07.md stage chain unattended with `codex exec`.

.DESCRIPTION
    Repeatedly resolves the next pending stage via next-prompt.ps1 and runs it through
    Codex non-interactively. Stops when:
      - no runnable stage remains (all done, or everything is blocked by a closure gate),
      - the next stage is conditional (a human must judge whether it is needed),
      - Codex fails, or
      - a stage finishes without marking itself `**Status:` done (guards against an
        infinite loop re-running the same stage).

    Each run's transcript is written to granville/docs/prompt-chain-logs/.

.PARAMETER MaxStages
    Safety cap on how many stages to run in one invocation. Default 6.

.PARAMETER DryRun
    Print which stage would run next and exit.

.EXAMPLE
    ./run-prompt-chain.ps1 -MaxStages 3
#>
param(
    [int]$MaxStages = 6,
    [switch]$DryRun
)

$ErrorActionPreference = "Stop"
$nextPrompt = Join-Path $PSScriptRoot "next-prompt.ps1"
$promptFile = Join-Path (Split-Path $PSScriptRoot -Parent) "docs/AI-PROMPTS-2026-07.md"
$logDir = Join-Path (Split-Path $PSScriptRoot -Parent) "docs/prompt-chain-logs"
New-Item -ItemType Directory -Force -Path $logDir | Out-Null

function Get-NextStageHeader {
    # next-prompt.ps1 reports via Write-Host, so redirect the information stream (6) too.
    $out = & $nextPrompt 6>&1 2>&1 | Out-String
    if ($out -match '=== (WP[0-9A-Za-z.-]+) · ([^=]*?) ===\s*\r?\nStage (\d+)') {
        return [pscustomobject]@{
            Package = $Matches[1]; Title = $Matches[2].Trim(); Stage = [int]$Matches[3]
            Conditional = ($out -match 'NOTE: conditional stage')
            Raw = $out
        }
    }
    return [pscustomobject]@{ Package = $null; Raw = $out }
}

for ($n = 1; $n -le $MaxStages; $n++) {
    $next = Get-NextStageHeader
    if (-not $next.Package) {
        Write-Host "`nNo runnable stage remains:" -ForegroundColor Yellow
        Write-Host $next.Raw
        break
    }

    $label = "$($next.Package)-stage$($next.Stage)"
    Write-Host "`n=== [$n/$MaxStages] Running $label — $($next.Title) ===" -ForegroundColor Green

    if ($next.Conditional) {
        Write-Host "$label is conditional — stopping for a human decision." -ForegroundColor Yellow
        break
    }
    if ($DryRun) { Write-Host "(dry run — not launching Codex)" -ForegroundColor Gray; break }

    $log = Join-Path $logDir "$label.log"
    & $nextPrompt -Package $next.Package -Stage $next.Stage -Exec -LogFile $log
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        Write-Host "Codex exited $code for $label. Transcript: $log" -ForegroundColor Red
        exit $code
    }

    # Progress guard: the stage must have marked itself done, or we would re-run it forever.
    $after = Get-NextStageHeader
    if ($after.Package -eq $next.Package -and $after.Stage -eq $next.Stage) {
        Write-Host "$label did not append a '**Status:' line to $promptFile — stopping." -ForegroundColor Red
        Write-Host "Transcript: $log"
        exit 1
    }
    Write-Host "✓ $label complete. Transcript: $log" -ForegroundColor Green
}

Write-Host "`nChain run finished." -ForegroundColor Cyan
& git -C (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) log --oneline -8
