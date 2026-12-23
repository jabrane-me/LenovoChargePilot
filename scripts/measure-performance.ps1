[CmdletBinding()]
param(
    [string]$InstallRoot = '',
    [string]$UserDataRoot = '',
    [ValidateRange(5, 600)]
    [int]$WarmupSeconds = 30,
    [ValidateRange(10, 1800)]
    [int]$SampleSeconds = 120,
    [ValidateRange(1, 60)]
    [int]$IntervalSeconds = 5,
    [string]$OutputPath = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
if ([string]::IsNullOrWhiteSpace($InstallRoot)) {
    $InstallRoot = Join-Path $env:LOCALAPPDATA 'Programs\ChargePilot'
}
if ([string]::IsNullOrWhiteSpace($UserDataRoot)) {
    $UserDataRoot = Join-Path $env:LOCALAPPDATA 'ChargePilot'
}
$InstallRoot = [IO.Path]::GetFullPath($InstallRoot)
$UserDataRoot = [IO.Path]::GetFullPath($UserDataRoot)
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $repoRoot 'artifacts\performance\idle-performance.json'
}
$OutputPath = [IO.Path]::GetFullPath($OutputPath)
$artifactRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts')).TrimEnd('\') + '\'
if (-not $OutputPath.StartsWith($artifactRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw "OutputPath must remain under '$artifactRoot'."
}

$enginePath = [IO.Path]::GetFullPath((Join-Path $InstallRoot 'ChargePilot.Engine.exe'))
$appPath = [IO.Path]::GetFullPath((Join-Path $InstallRoot 'ChargePilot.App.exe'))
foreach ($requiredPath in @($enginePath, $appPath)) {
    if (-not (Test-Path -LiteralPath $requiredPath -PathType Leaf)) {
        throw "Installed executable is missing: $requiredPath"
    }
}

function Get-ProcessSnapshot {
    $knownPaths = @{
        ([IO.Path]::GetFullPath($enginePath)) = 'Agent'
        ([IO.Path]::GetFullPath($appPath)) = 'TrayClient'
    }
    $processes = @(Get-CimInstance Win32_Process -Filter "Name = 'ChargePilot.Engine.exe' OR Name = 'ChargePilot.App.exe'" -ErrorAction SilentlyContinue)
    $snapshot = @()
    foreach ($process in $processes) {
        if ([string]::IsNullOrWhiteSpace([string]$process.ExecutablePath)) {
            continue
        }
        $path = [IO.Path]::GetFullPath([string]$process.ExecutablePath)
        if (-not $knownPaths.ContainsKey($path)) {
            continue
        }
        try {
            $sampledProcess = Get-Process -Id ([int]$process.ProcessId) -ErrorAction Stop
            $snapshot += [pscustomobject]@{
                Kind = $knownPaths[$path]
                ProcessId = [int]$process.ProcessId
                CpuSeconds = $sampledProcess.TotalProcessorTime.TotalSeconds
                WorkingSetBytes = [int64]$sampledProcess.WorkingSet64
                PrivateBytes = [int64]$sampledProcess.PrivateMemorySize64
            }
        }
        catch [System.ArgumentException] {
            # Process exited between CIM and Get-Process snapshots.
        }
        catch [System.InvalidOperationException] {
            # Process exited between CIM and Get-Process snapshots.
        }
    }
    return $snapshot
}

$initialSnapshot = @(Get-ProcessSnapshot)
if ($initialSnapshot.Count -eq 0) {
    throw "No running ChargePilot.Engine.exe or ChargePilot.App.exe processes were found at '$InstallRoot'. Start ChargePilot before measuring performance."
}

function Get-Sum {
    param([object[]]$Items, [string]$Property)
    if ($null -eq $Items -or $Items.Count -eq 0) {
        return 0.0
    }
    return [double](($Items | Measure-Object -Property $Property -Sum).Sum)
}

function Get-WorkingSetMiB {
    param([object[]]$Items)
    return [Math]::Round((Get-Sum -Items $Items -Property 'WorkingSetBytes') / 1MB, 2)
}

function Get-PrivateMiB {
    param([object[]]$Items)
    return [Math]::Round((Get-Sum -Items $Items -Property 'PrivateBytes') / 1MB, 2)
}

Write-Host "Warming ChargePilot for $WarmupSeconds second(s)..."
$warmupDeadline = [DateTime]::UtcNow.AddSeconds($WarmupSeconds)
while ([DateTime]::UtcNow -lt $warmupDeadline) {
    [void](Get-ProcessSnapshot)
    $remaining = ($warmupDeadline - [DateTime]::UtcNow).TotalSeconds
    if ($remaining -gt 0) {
        Start-Sleep -Seconds ([Math]::Min($IntervalSeconds, [Math]::Ceiling($remaining)))
    }
}

$previous = @(Get-ProcessSnapshot)
if ($previous.Count -eq 0) {
    throw "ChargePilot processes exited during warmup; aborting performance measurement."
}
$previousById = @{}
foreach ($item in $previous) {
    $previousById[$item.ProcessId] = $item
}
$previousTime = [DateTime]::UtcNow
$sampleDeadline = $previousTime.AddSeconds($SampleSeconds)
$samples = @()
while ([DateTime]::UtcNow -lt $sampleDeadline) {
    Start-Sleep -Seconds $IntervalSeconds
    $now = [DateTime]::UtcNow
    $current = @(Get-ProcessSnapshot)
    $elapsedSeconds = [Math]::Max(0.001, ($now - $previousTime).TotalSeconds)
    $agentCpuSeconds = 0.0
    $trayCpuSeconds = 0.0
    foreach ($item in $current) {
        if (-not $previousById.ContainsKey($item.ProcessId)) {
            continue
        }
        $delta = [Math]::Max(0.0, $item.CpuSeconds - $previousById[$item.ProcessId].CpuSeconds)
        if ($item.Kind -eq 'Agent') {
            $agentCpuSeconds += $delta
        }
        else {
            $trayCpuSeconds += $delta
        }
    }
    $processorCount = [Math]::Max(1, [Environment]::ProcessorCount)
    $samples += [ordered]@{
        timestampUtc = $now.ToString('o')
        processCount = $current.Count
        agentProcessCount = @($current | Where-Object Kind -eq 'Agent').Count
        trayProcessCount = @($current | Where-Object Kind -eq 'TrayClient').Count
        agentCpuPercent = [Math]::Round(($agentCpuSeconds / $elapsedSeconds / $processorCount) * 100, 4)
        trayCpuPercent = [Math]::Round(($trayCpuSeconds / $elapsedSeconds / $processorCount) * 100, 4)
        totalCpuPercent = [Math]::Round((($agentCpuSeconds + $trayCpuSeconds) / $elapsedSeconds / $processorCount) * 100, 4)
        agentWorkingSetMiB = Get-WorkingSetMiB -Items @($current | Where-Object Kind -eq 'Agent')
        trayWorkingSetMiB = Get-WorkingSetMiB -Items @($current | Where-Object Kind -eq 'TrayClient')
        agentPrivateMiB = Get-PrivateMiB -Items @($current | Where-Object Kind -eq 'Agent')
        trayPrivateMiB = Get-PrivateMiB -Items @($current | Where-Object Kind -eq 'TrayClient')
    }
    $previousById = @{}
    foreach ($item in $current) {
        $previousById[$item.ProcessId] = $item
    }
    $previousTime = $now
}

$sampleObjects = @($samples | ForEach-Object { [pscustomobject]$_ })
function Get-Average {
    param([string]$Property)
    if ($sampleObjects.Count -eq 0) {
        return 0.0
    }
    return [Math]::Round([double](($sampleObjects | Measure-Object -Property $Property -Average).Average), 4)
}
function Get-Maximum {
    param([string]$Property)
    if ($sampleObjects.Count -eq 0) {
        return 0.0
    }
    return [Math]::Round([double](($sampleObjects | Measure-Object -Property $Property -Maximum).Maximum), 4)
}

$runtimeStatePath = Join-Path $UserDataRoot 'runtime-state.json'
$logDirectory = Join-Path $UserDataRoot 'logs'
$report = [ordered]@{
    schemaVersion = 1
    product = 'ChargePilot'
    measuredAtUtc = [DateTime]::UtcNow.ToString('o')
    installRoot = $InstallRoot
    userDataRoot = $UserDataRoot
    warmupSeconds = $WarmupSeconds
    sampleSeconds = $SampleSeconds
    intervalSeconds = $IntervalSeconds
    processorCount = [Environment]::ProcessorCount
    sampleCount = $sampleObjects.Count
    summary = [ordered]@{
        averageAgentCpuPercent = Get-Average -Property 'agentCpuPercent'
        maximumAgentCpuPercent = Get-Maximum -Property 'agentCpuPercent'
        averageTrayCpuPercent = Get-Average -Property 'trayCpuPercent'
        maximumTrayCpuPercent = Get-Maximum -Property 'trayCpuPercent'
        averageTotalCpuPercent = Get-Average -Property 'totalCpuPercent'
        maximumTotalCpuPercent = Get-Maximum -Property 'totalCpuPercent'
        maximumAgentWorkingSetMiB = Get-Maximum -Property 'agentWorkingSetMiB'
        maximumTrayWorkingSetMiB = Get-Maximum -Property 'trayWorkingSetMiB'
        maximumAgentPrivateMiB = Get-Maximum -Property 'agentPrivateMiB'
        maximumTrayPrivateMiB = Get-Maximum -Property 'trayPrivateMiB'
    }
    runtimeStateLastWriteUtc = if (Test-Path -LiteralPath $runtimeStatePath) { (Get-Item -LiteralPath $runtimeStatePath).LastWriteTimeUtc.ToString('o') } else { $null }
    logFileCount = if (Test-Path -LiteralPath $logDirectory) { @(Get-ChildItem -LiteralPath $logDirectory -File).Count } else { 0 }
    samples = $samples
}

New-Item -ItemType Directory -Path (Split-Path -Parent $OutputPath) -Force | Out-Null
$report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $OutputPath -Encoding UTF8
Write-Host "Idle performance report written to $OutputPath"
Write-Host (
    'Samples: {0}; Agent CPU avg/max: {1:N4}%/{2:N4}%; Tray CPU avg/max: {3:N4}%/{4:N4}%; Max Private MiB (Agent/Tray): {5:N2}/{6:N2}' -f
    $report.sampleCount,
    $report.summary.averageAgentCpuPercent,
    $report.summary.maximumAgentCpuPercent,
    $report.summary.averageTrayCpuPercent,
    $report.summary.maximumTrayCpuPercent,
    $report.summary.maximumAgentPrivateMiB,
    $report.summary.maximumTrayPrivateMiB
)
