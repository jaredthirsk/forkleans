#!/usr/bin/env pwsh

[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',

    [ValidateRange(1, 120)]
    [int] $StartupTimeoutSeconds = 30,

    [switch] $NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$testRoot = $PSScriptRoot
$serverProject = Join-Path $testRoot 'Orleans.Rpc.IntegrationTest.Server/Orleans.Rpc.IntegrationTest.Server.csproj'
$clientProject = Join-Path $testRoot 'Orleans.Rpc.IntegrationTest.Client/Orleans.Rpc.IntegrationTest.Client.csproj'

function Invoke-NativeChecked {
    param(
        [Parameter(Mandatory)] [string] $Command,
        [Parameter(Mandatory)] [string[]] $Arguments
    )

    Write-Host "> $Command $($Arguments -join ' ')" -ForegroundColor DarkGray
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed with exit code ${LASTEXITCODE}: $Command $($Arguments -join ' ')"
    }
}

function Get-AvailableUdpPort {
    $socket = [System.Net.Sockets.UdpClient]::new(
        [System.Net.Sockets.AddressFamily]::InterNetwork)
    try {
        $socket.Client.Bind([System.Net.IPEndPoint]::new(
            [System.Net.IPAddress]::Loopback, 0))
        return ([System.Net.IPEndPoint] $socket.Client.LocalEndPoint).Port
    } finally {
        $socket.Dispose()
    }
}

$serverJob = $null
try {
    if (-not $NoBuild) {
        Write-Host 'Building RPC integration harness...' -ForegroundColor Cyan
        Invoke-NativeChecked -Command 'dotnet' -Arguments @(
            'build', $serverProject, '-c', $Configuration, '--nologo')
        Invoke-NativeChecked -Command 'dotnet' -Arguments @(
            'build', $clientProject, '-c', $Configuration, '--nologo')
    }

    $port = Get-AvailableUdpPort
    Write-Host "Starting RPC integration server on 127.0.0.1:$port..." -ForegroundColor Cyan
    $serverJob = Start-Job -ArgumentList $testRoot, $serverProject, $Configuration, $port -ScriptBlock {
        param($WorkingDirectory, $Project, $BuildConfiguration, $Port)

        Set-Location $WorkingDirectory
        & dotnet run --project $Project -c $BuildConfiguration --no-build -- $Port
        if ($LASTEXITCODE -ne 0) {
            throw "RPC integration server exited with code $LASTEXITCODE."
        }
    }

    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($StartupTimeoutSeconds)
    while ($true) {
        $serverOutput = @($serverJob.ChildJobs[0].Output | ForEach-Object { $_.ToString() })
        if ($serverOutput -match '\[SERVER\] RPC Server started') {
            break
        }

        if ($serverJob.State -ne [System.Management.Automation.JobState]::Running) {
            Receive-Job -Job $serverJob -Keep | Out-Host
            throw "RPC integration server stopped before reporting readiness (state: $($serverJob.State))."
        }

        if ([DateTimeOffset]::UtcNow -ge $deadline) {
            Receive-Job -Job $serverJob -Keep | Out-Host
            throw "RPC integration server did not report readiness within $StartupTimeoutSeconds seconds."
        }

        Start-Sleep -Milliseconds 200
    }

    Write-Host 'Running RPC integration client...' -ForegroundColor Cyan
    Invoke-NativeChecked -Command 'dotnet' -Arguments @(
        'run', '--project', $clientProject, '-c', $Configuration, '--no-build',
        '--', '127.0.0.1', $port.ToString())

    Write-Host 'RPC integration harness passed.' -ForegroundColor Green
} finally {
    if ($null -ne $serverJob) {
        Stop-Job -Job $serverJob -ErrorAction SilentlyContinue
        Remove-Job -Job $serverJob -Force -ErrorAction SilentlyContinue
    }
}
