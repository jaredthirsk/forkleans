#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Runs a one-off Codex task unattended, with the same sandbox settings the prompt chain uses.

.DESCRIPTION
    Used for stages that need a hand-written prompt rather than the verbatim prompt-pack text
    (e.g. resuming an OpenSpec stage after its proposal gate was approved).

.PARAMETER PromptFile
    File containing the prompt text.

.PARAMETER Model
    Codex model id (e.g. gpt-5.6-sol).

.PARAMETER Effort
    Reasoning effort (low|medium|high|xhigh|max|ultra).

.PARAMETER LogFile
    Transcript destination.
#>
param(
    [Parameter(Mandatory)][string]$PromptFile,
    [Parameter(Mandatory)][string]$Model,
    [string]$Effort = "high",
    [string]$LogFile
)

$ErrorActionPreference = "Stop"
if (-not (Test-Path $PromptFile)) { Write-Error "Prompt file not found: $PromptFile" }

$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$gitDir = (Join-Path $repoRoot '.git') -replace '\\', '/'
$prompt = Get-Content $PromptFile -Raw

$codexArgs = @(
    'exec'
    '--model', $Model
    '--config', "model_reasoning_effort=`"$Effort`""
    '--config', 'approval_policy="never"'
    '--config', 'sandbox_workspace_write.network_access=true'
    '--config', "sandbox_workspace_write.writable_roots=[`"$gitDir`"]"
    '--sandbox', 'workspace-write'
    $prompt
)

Write-Host "codex exec --model $Model (effort=$Effort, sandbox=workspace-write)" -ForegroundColor Cyan
if ($LogFile) {
    & codex @codexArgs 2>&1 | Tee-Object -FilePath $LogFile
} else {
    & codex @codexArgs
}
exit $LASTEXITCODE
