#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Finds the next pending stage prompt in granville/docs/AI-PROMPTS-2026-07.md.

.DESCRIPTION
    Parses the prompt pack, treats any stage followed by a "**Status: done" line as
    complete, and prints the first pending stage (its package, title, model/effort, and
    the full prompt body) so it can be pasted into a fresh Claude Code session — or
    launched directly with -Launch.

    Conditional stages ("only if Stage N found real issues") cannot be auto-judged: if a
    validation round came back clean, mark the remaining stages of that package done by
    adding a "**Status: skipped — not needed.**" line under them (the parser treats
    "**Status:" of any kind as complete), or select explicitly with -Package/-Stage.

.PARAMETER Package
    Select a specific package (e.g. "WP-D") instead of the first pending one.

.PARAMETER Stage
    Select a specific stage number within -Package.

.PARAMETER List
    Print a status table of every package/stage instead of a prompt.

.PARAMETER Launch
    Launch `claude` with the stage's mapped model and the prompt as the initial message.
    (Reasoning-effort level cannot be set from the CLI — set it in the session per the
    printed reminder.)

.EXAMPLE
    ./next-prompt.ps1            # show the next pending prompt
    ./next-prompt.ps1 -List      # overview of all stages
    ./next-prompt.ps1 -Package WP-D -Stage 3 -Launch
#>
param(
    [string]$Package,
    [int]$Stage,
    [switch]$List,
    [switch]$Launch,
    [string]$PromptFile = (Join-Path (Split-Path $PSScriptRoot -Parent) "docs/AI-PROMPTS-2026-07.md")
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path $PromptFile)) { Write-Error "Prompt pack not found: $PromptFile" }
$lines = Get-Content $PromptFile

# Parse into stages: package headers "# WP-X · ...", stage headers "## Stage N — Title (Model...)",
# prompt body delimited by lines that are exactly "--", completion marker "**Status:".
$stages = @()
$currentPackage = $null
$current = $null

function Close-Stage {
    param($s)
    if ($null -ne $s) { $script:stages += $s }
}

for ($i = 0; $i -lt $lines.Count; $i++) {
    $line = $lines[$i]
    if ($line -match '^# (WP-[A-Z0-9]+)\s*·\s*(.*)$') {
        Close-Stage $current; $current = $null
        $currentPackage = [pscustomobject]@{ Id = $Matches[1]; Title = $Matches[2].Trim() }
        continue
    }
    if ($line -match '^## Stage (\d+) — ([^(]+)\(([^)]+)\)') {
        Close-Stage $current
        $current = [pscustomobject]@{
            Package     = $currentPackage.Id
            PackageTitle= $currentPackage.Title
            Stage       = [int]$Matches[1]
            Title       = $Matches[2].Trim()
            Model       = $Matches[3].Trim()
            Conditional = ($line -match 'only if')
            Done        = $false
            Prompt      = $null
            _inPrompt   = $false
            _buf        = New-Object System.Collections.Generic.List[string]
        }
        continue
    }
    if ($null -eq $current) { continue }
    if ($line -eq '--') {
        if (-not $current._inPrompt -and $null -eq $current.Prompt) { $current._inPrompt = $true; continue }
        if ($current._inPrompt) {
            $current._inPrompt = $false
            $current.Prompt = ($current._buf -join "`n").Trim()
            continue
        }
        continue
    }
    if ($current._inPrompt) { $current._buf.Add($line); continue }
    if ($line -match '^\*\*Status:') { $current.Done = $true }
}
Close-Stage $current

if ($stages.Count -eq 0) { Write-Error "No stages parsed from $PromptFile" }

if ($List) {
    $stages | ForEach-Object {
        [pscustomobject]@{
            Package = $_.Package
            Stage   = $_.Stage
            Status  = if ($_.Done) { 'done' } elseif ($_.Conditional) { 'pending (conditional)' } else { 'pending' }
            Model   = $_.Model
            Title   = $_.Title
        }
    } | Format-Table -AutoSize
    return
}

$selected =
    if ($Package) {
        $candidates = $stages | Where-Object { $_.Package -eq $Package }
        if (-not $candidates) { Write-Error "Unknown package: $Package" }
        if ($Stage) {
            $s = $candidates | Where-Object { $_.Stage -eq $Stage }
            if (-not $s) { Write-Error "No Stage $Stage in $Package" }
            $s
        } else {
            $s = $candidates | Where-Object { -not $_.Done } | Select-Object -First 1
            if (-not $s) { Write-Error "All stages of $Package are marked done." }
            $s
        }
    } else {
        $s = $stages | Where-Object { -not $_.Done } | Select-Object -First 1
        if (-not $s) { Write-Host "All stages in the prompt pack are marked done." -ForegroundColor Green; return }
        $s
    }

Write-Host "=== $($selected.Package) · $($selected.PackageTitle) ===" -ForegroundColor Green
Write-Host "Stage $($selected.Stage) — $($selected.Title) ($($selected.Model))" -ForegroundColor Cyan
if ($selected.Conditional) {
    Write-Host "NOTE: conditional stage — run only if the previous validation round found real issues." -ForegroundColor Yellow
}
Write-Host ""

if (-not $selected.Prompt) { Write-Error "Parsed no prompt body for this stage — check the file's -- delimiters." }

# Map the human model label to a claude CLI model id.
$modelId = switch -Regex ($selected.Model) {
    'Fable'  { 'claude-fable-5'; break }
    'Opus'   { 'claude-opus-4-8'; break }
    'Sonnet' { 'claude-sonnet-5'; break }
    default  { $null }
}

if ($Launch) {
    if (-not $modelId) { Write-Error "Cannot map model label '$($selected.Model)' to a CLI model id." }
    Write-Host "Reminder: set the session's reasoning effort to match '$($selected.Model)' (not settable via CLI)." -ForegroundColor Yellow
    Write-Host "Launching: claude --model $modelId <prompt>" -ForegroundColor Cyan
    & claude --model $modelId $selected.Prompt
} else {
    Write-Host $selected.Prompt
    Write-Host ""
    Write-Host "(-Launch to start: claude --model $modelId; set effort '$($selected.Model)' in-session)" -ForegroundColor Gray
}
