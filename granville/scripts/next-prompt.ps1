#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Finds the next pending stage prompt in granville/docs/AI-PROMPTS-2026-07.md.

.DESCRIPTION
    Parses package workflow metadata and stage status. By default it prints the highest-
    priority pending stage whose package dependencies are explicitly closed. A package
    which has completed every stage but still needs a human closure gate remains blocked.

    Conditional stages ("only if Stage N found real issues") cannot be auto-judged: if a
    validation round came back clean, mark the remaining stages of that package done by
    adding a "**Status: skipped — not needed.**" line under them (the parser treats
    "**Status:" of any kind as complete), or select explicitly with -Package/-Stage.

.PARAMETER Package
    Select a specific package (e.g. "WP1.3") instead of the first pending one.

.PARAMETER Stage
    Select a specific stage number within -Package.

.PARAMETER List
    Print a status table of every package/stage instead of a prompt.

.PARAMETER Launch
    Launch an interactive `codex` session with the stage's mapped GPT-5.6 model, reasoning
    effort, and prompt as the initial message.

.PARAMETER Claude
    With -Launch, use an interactive `claude` session instead of Codex. The mapped Claude
    model, effort, and initial prompt are supplied on the command line.

.PARAMETER Exec
    Run the stage non-interactively via `codex exec` (unattended). Used by
    run-prompt-chain.ps1 to automate the whole prompt chain.

.PARAMETER LogFile
    With -Exec, tee the Codex transcript to this file.

.EXAMPLE
    ./next-prompt.ps1            # show the next pending prompt
    ./next-prompt.ps1 -List      # overview of all stages
    ./next-prompt.ps1 -Package WP1.3 -Stage 3 -Launch          # Codex (default)
    ./next-prompt.ps1 -Package WP1.3 -Stage 3 -Launch -Claude  # Claude
#>
param(
    [string]$Package,
    [int]$Stage,
    [switch]$List,
    [switch]$Launch,
    [switch]$Claude,
    [switch]$Exec,
    [switch]$Force,
    [string]$LogFile,
    [string]$PromptFile = (Join-Path (Split-Path $PSScriptRoot -Parent) "docs/AI-PROMPTS-2026-07.md")
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path $PromptFile)) { Write-Error "Prompt pack not found: $PromptFile" }
$lines = Get-Content $PromptFile

# Package metadata is an HTML comment immediately below the package header:
# <!-- workflow: priority=10; depends=WP1.1,WP1.2; closure=closed|pending|none -->
# Dependencies require `closure=closed`; an omitted workflow line defaults to no dependencies,
# no closure gate, and file-order priority.
$stages = @()
$packages = @{}
$currentPackage = $null
$current = $null

function Close-Stage {
    param($s)
    if ($null -ne $s) { $script:stages += $s }
}

for ($i = 0; $i -lt $lines.Count; $i++) {
    $line = $lines[$i]
    if ($line -match '^# (WP[0-9][0-9A-Za-z.-]*)\s*·\s*(.*)$') {
        Close-Stage $current; $current = $null
        $currentPackage = [pscustomobject]@{
            Id = $Matches[1]; Title = $Matches[2].Trim(); Priority = 1000 + $packages.Count
            Depends = @(); Closure = 'none'
        }
        $packages[$currentPackage.Id] = $currentPackage
        continue
    }
    if ($null -ne $currentPackage -and $line -match '^<!-- workflow:\s*(.*?)\s*-->$') {
        foreach ($part in ($Matches[1] -split ';')) {
            $pair = $part.Trim() -split '=', 2
            if ($pair.Count -ne 2) { continue }
            switch ($pair[0].Trim()) {
                'priority' { $currentPackage.Priority = [int]$pair[1].Trim() }
                'depends' {
                    $value = $pair[1].Trim()
                    $currentPackage.Depends = if ($value -and $value -ne 'none') {
                        @($value -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
                    } else { @() }
                }
                'closure' { $currentPackage.Closure = $pair[1].Trim().ToLowerInvariant() }
            }
        }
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
            Priority    = $currentPackage.Priority
            Conditional = ($line -match 'only if')
            Done        = $false
            StatusText  = $null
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
    if ($line -match '^\*\*Status:') { $current.Done = $true; $current.StatusText = $line }
}
Close-Stage $current

if ($stages.Count -eq 0) { Write-Error "No stages parsed from $PromptFile" }

function Get-GptAlternative {
    param([string]$model, [string]$package, [string]$title)
    if ($package -eq 'WP5.1' -or $title -match 'security|adversarial') {
        return 'GPT-5.6 Sol, ultra effort'
    }
    switch -Regex ($model) {
        'Fable'                         { return 'GPT-5.6 Sol, max effort' }
        'Opus.*1M'                     { return 'GPT-5.6 Sol, high effort (split inputs if 1M context was required)' }
        'Opus.*fast'                   { return 'GPT-5.6 Terra, medium effort' }
        'Opus'                         { return 'GPT-5.6 Terra, xhigh effort' }
        'Sonnet.*high'                 { return 'GPT-5.6 Terra, high effort' }
        'Sonnet.*fresh.*newcomer'      { return 'GPT-5.6 Luna, high effort' }
        'Sonnet'                       { return 'GPT-5.6 Luna, high effort' }
        default                        { return $null }
    }
}

function Get-BlockedBy {
    param($stage)
    $package = $packages[$stage.Package]
    @($package.Depends | Where-Object { $_ } | Where-Object {
        -not $packages.ContainsKey([string]$_) -or $packages[[string]$_].Closure -ne 'closed'
    })
}

function Get-StageBlockers {
    param($stage)
    $blockers = [System.Collections.Generic.List[string]]::new()
    foreach ($dependency in (Get-BlockedBy $stage)) { $blockers.Add($dependency) }
    if ($stage.Stage -eq 2) {
        $implementation = $stages | Where-Object {
            $_.Package -eq $stage.Package -and $_.Stage -eq 1
        } | Select-Object -First 1
        if ($null -eq $implementation -or
            $implementation.StatusText -notmatch '[0-9a-f]{7,}[^\r\n]*\.{2}[^\r\n]*[0-9a-f]{7,}') {
            $blockers.Add('Stage 1 must pin an exact <first>..<last> commit range')
        }
    }
    @($blockers)
}

if ($List) {
    $stages | ForEach-Object {
        [pscustomobject]@{
            Package = $_.Package
            Stage   = $_.Stage
            Status  = if ($_.Done) { 'done' } elseif ($_.Conditional) { 'pending (conditional)' } else { 'pending' }
            BlockedBy = (Get-StageBlockers $_) -join ','
            Closure = $packages[$_.Package].Closure
            Model   = $_.Model
            GptAlternative = Get-GptAlternative $_.Model $_.Package $_.Title
            Title   = $_.Title
        }
    } | Format-Table -AutoSize
    return
}

$selected =
    if ($Package) {
        $candidates = $stages | Where-Object { $_.Package -eq $Package }
        if (-not $candidates) { Write-Error "Unknown package: $Package" }
        $requestedStage = if ($Stage) { $Stage } else { ($candidates | Where-Object { -not $_.Done } | Select-Object -First 1).Stage }
        $blockedBy = @(Get-StageBlockers ($candidates | Where-Object Stage -eq $requestedStage | Select-Object -First 1))
        if ($blockedBy.Count -gt 0) {
            Write-Error "$Package is blocked: $($blockedBy -join '; '). Satisfy the recorded workflow gate instead of bypassing it."
        }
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
        # Never skip over a blocked earlier stage to launch a later stage in the same package.
        $pendingHeads = $stages | Group-Object Package | ForEach-Object {
            $_.Group | Where-Object { -not $_.Done } | Sort-Object Stage | Select-Object -First 1
        }
        $s = $pendingHeads | Where-Object { (Get-StageBlockers $_).Count -eq 0 } |
            Sort-Object Priority, @{ Expression = { [array]::IndexOf($stages, $_) } } |
            Select-Object -First 1
        if (-not $s) {
            $pending = @($stages | Where-Object { -not $_.Done })
            if ($pending.Count -eq 0) { Write-Host "All stages in the prompt pack are marked done." -ForegroundColor Green; return }
            Write-Host "No pending stage is runnable: all are blocked by package closure gates." -ForegroundColor Yellow
            $pending | Select-Object -Unique Package | ForEach-Object {
                $sample = $pending | Where-Object Package -eq $_.Package | Select-Object -First 1
                Write-Host "  $($_.Package): $((Get-StageBlockers $sample) -join ', ')"
            }
            return
        }
        $s
    }

Write-Host "=== $($selected.Package) · $($selected.PackageTitle) ===" -ForegroundColor Green
Write-Host "Stage $($selected.Stage) — $($selected.Title) ($($selected.Model))" -ForegroundColor Cyan
Write-Host ""
$gptAlternative = Get-GptAlternative $selected.Model $selected.Package $selected.Title

if (-not $selected.Prompt) { Write-Error "Parsed no prompt body for this stage — check the file's -- delimiters." }

# Map the human model label to Claude CLI settings.
$claudeModelId = switch -Regex ($selected.Model) {
    'Fable'  { 'claude-fable-5'; break }
    'Opus'   { 'claude-opus-4-8'; break }
    'Sonnet' { 'claude-sonnet-5'; break }
    default  { $null }
}
$claudeEffort = switch -Regex ($selected.Model) {
    'max'                 { 'max'; break }
    'xhigh'               { 'xhigh'; break }
    'high|extended|1M'    { 'high'; break }
    'medium|fast'         { 'medium'; break }
    default               { 'high' }
}

# Derive Codex CLI settings from the displayed GPT alternative.
$codexModelId = $null
$codexEffort = $null
if ($gptAlternative -match '^GPT-5\.6 (Sol|Terra|Luna), (low|medium|high|xhigh|max|ultra) effort') {
    $codexModelId = "gpt-5.6-$($Matches[1].ToLowerInvariant())"
    $codexEffort = $Matches[2]
}

if ($Exec) {
    if (-not $codexModelId -or -not $codexEffort) {
        Write-Error "Cannot map model label '$($selected.Model)' to Codex model and effort settings."
    }
    if ($selected.Conditional -and -not $Force) {
        Write-Host "Conditional stage — a human must decide whether it is needed. Re-run with -Force to run it." -ForegroundColor Yellow
        exit 3
    }
    # Unattended, but still sandboxed: writes confined to the workspace, network allowed so
    # restore/build/test work. Approvals are off because nobody is at the keyboard.
    # .git is read-only under workspace-write by default; stages must be able to commit.
    $repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
    $gitDir = (Join-Path $repoRoot '.git') -replace '\\', '/'
    $codexArgs = @(
        'exec'
        '--model', $codexModelId
        '--config', "model_reasoning_effort=`"$codexEffort`""
        '--config', 'approval_policy="never"'
        '--config', 'sandbox_workspace_write.network_access=true'
        '--config', "sandbox_workspace_write.writable_roots=[`"$gitDir`"]"
        '--sandbox', 'workspace-write'
        $selected.Prompt
    )
    Write-Host "codex exec --model $codexModelId (effort=$codexEffort, sandbox=workspace-write)" -ForegroundColor Cyan
    if ($LogFile) {
        & codex @codexArgs 2>&1 | Tee-Object -FilePath $LogFile
    } else {
        & codex @codexArgs
    }
    exit $LASTEXITCODE
}

if ($Launch) {
    if ($Claude) {
        if (-not $claudeModelId) { Write-Error "Cannot map model label '$($selected.Model)' to a Claude model id." }
        Write-Host "Launching interactive Claude: claude --model $claudeModelId --effort $claudeEffort <prompt>" -ForegroundColor Cyan
        & claude --model $claudeModelId --effort $claudeEffort $selected.Prompt
    } else {
        if (-not $codexModelId -or -not $codexEffort) {
            Write-Error "Cannot map model label '$($selected.Model)' to Codex model and effort settings."
        }
        $effortConfig = "model_reasoning_effort=`"$codexEffort`""
        Write-Host "Launching interactive Codex: codex --model $codexModelId --config '$effortConfig' <prompt>" -ForegroundColor Cyan
        & codex --model $codexModelId --config $effortConfig $selected.Prompt
    }
} else {
    Write-Host "-----"
    Write-Host $selected.Prompt
    Write-Host "-----"
    Write-Host ""

Write-Host "— Claude: $($selected.Model)" -ForegroundColor White
if ($gptAlternative) {
    Write-Host "-    GPT: $gptAlternative" -ForegroundColor White
}
if ($selected.Conditional) {
    Write-Host ""
    Write-Host "NOTE: conditional stage — run only if the previous validation round found real issues." -ForegroundColor Yellow
}

    Write-Host "To Launch:"
    Write-Host ""
    Write-Host "granville/scripts/next-prompt.ps1 -Launch  # Codex $codexModelId/$codexEffort" -ForegroundColor Gray
    Write-Host ""
    Write-Host "granville/scripts/next-prompt.ps1 -Launch -Claude # Claude $claudeModelId/$claudeEffort" -ForegroundColor Gray
    Write-Host ""
}