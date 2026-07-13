#!/usr/bin/env pwsh

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [datetime] $StartTime,

    [Parameter(Mandatory)]
    [datetime] $EndTime,

    [string] $LogDirectory = (Join-Path $PSScriptRoot '..' 'logs'),

    [ValidateRange(1, 100)]
    [int] $ExpectedBotCount = 3,

    [ValidateRange(1, 300)]
    [double] $MaxStatusGapSeconds = 10
)

$ErrorActionPreference = 'Stop'

if ($EndTime -le $StartTime) {
    throw 'EndTime must be later than StartTime.'
}

$resolvedLogDirectory = [System.IO.Path]::GetFullPath($LogDirectory)
$botLogs = @(
    Get-ChildItem -Path $resolvedLogDirectory -Filter 'bot-*.log' -File |
        Where-Object Name -Match '^bot-\d+\.log$' |
        Sort-Object Name
)
if ($botLogs.Count -ne $ExpectedBotCount) {
    throw "Expected $ExpectedBotCount bot logs in '$resolvedLogDirectory', found $($botLogs.Count)."
}

$timestampPattern = '^(?<timestamp>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) '
$healthyPattern = 'status - Connected: True, WorldState: True'
$transitionPattern = ' transitioned from zone '
$failurePattern = [regex]::new(
    'SignalR connection closed|SignalR.*(?:lost|reconnect|reconnecting)|MissingMethodException|' +
    'RPC request timeout|System\.TimeoutException|player.*evict|\bevicted\b|PROLONGED_MISMATCH|' +
    'transition (?:failed|failure)|SSL connection failure|UntrustedRoot|failed send|' +
    '\[(?:Error|Critical)\]|Exception',
    [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)

$passed = $true
$results = foreach ($botLog in $botLogs) {
    $windowLines = [System.Collections.Generic.List[string]]::new()
    $statusTimes = [System.Collections.Generic.List[datetime]]::new()
    $healthyStatuses = 0
    $transitions = 0
    $failures = 0

    foreach ($line in [System.IO.File]::ReadLines($botLog.FullName)) {
        $match = [regex]::Match($line, $timestampPattern)
        if (-not $match.Success) {
            continue
        }

        $timestamp = [datetime]::ParseExact(
            $match.Groups['timestamp'].Value,
            'yyyy-MM-dd HH:mm:ss.fff',
            [System.Globalization.CultureInfo]::InvariantCulture)
        if ($timestamp -lt $StartTime -or $timestamp -gt $EndTime) {
            continue
        }

        $windowLines.Add($line)
        if ($line.Contains('status -', [System.StringComparison]::Ordinal)) {
            $statusTimes.Add($timestamp)
            if ($line.Contains($healthyPattern, [System.StringComparison]::Ordinal)) {
                $healthyStatuses++
            }
        }
        if ($line.Contains($transitionPattern, [System.StringComparison]::Ordinal)) {
            $transitions++
        }
        if ($failurePattern.IsMatch($line)) {
            $failures++
        }
    }

    $coverageTimes = @($StartTime) + @($statusTimes) + @($EndTime)
    $maximumGap = 0.0
    for ($index = 1; $index -lt $coverageTimes.Count; $index++) {
        $gap = ($coverageTimes[$index] - $coverageTimes[$index - 1]).TotalSeconds
        $maximumGap = [Math]::Max($maximumGap, $gap)
    }

    $botPassed =
        $windowLines.Count -gt 0 -and
        $statusTimes.Count -gt 0 -and
        $healthyStatuses -eq $statusTimes.Count -and
        $transitions -gt 0 -and
        $failures -eq 0 -and
        $maximumGap -le $MaxStatusGapSeconds
    $passed = $passed -and $botPassed

    [pscustomobject]@{
        Bot = $botLog.BaseName
        StatusSamples = $statusTimes.Count
        HealthySamples = $healthyStatuses
        Transitions = $transitions
        MaximumGapSeconds = [Math]::Round($maximumGap, 3)
        FailureSignatures = $failures
        Passed = $botPassed
    }
}

$results | Format-Table -AutoSize

if (-not $passed) {
    throw 'Shooter soak verification failed.'
}

Write-Host "Shooter soak verification passed for $($botLogs.Count) bots from $StartTime through $EndTime."
