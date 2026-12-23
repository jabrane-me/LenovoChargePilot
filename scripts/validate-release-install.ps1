[CmdletBinding()]
param(
    [string]$PublishRoot = '',
    [string]$QaInstallRoot = '',
    [string]$QaDataRoot = '',
    [string]$ReportPath = '',
    [switch]$AllowLivePrimaryDisruption
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))

function Read-Utf8Json {
    param([Parameter(Mandatory = $true)][string]$Path)
    $text = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($Path)).TrimStart([char]0xFEFF)
    return $text | ConvertFrom-Json
}

$project = Read-Utf8Json -Path (Join-Path $repoRoot 'project.json')
$version = [string]$project.version
$publisher = [string]$project.publisherIdentity.publisher
if ([string]::IsNullOrWhiteSpace($version) -or [string]::IsNullOrWhiteSpace($publisher)) {
    throw 'project.json must define version and publisherIdentity.publisher.'
}

if ([string]::IsNullOrWhiteSpace($PublishRoot)) {
    $PublishRoot = Join-Path $repoRoot 'artifacts\publish\win-x64'
}
$tempQaToken = "ChargePilot.QA.$PID.$([Guid]::NewGuid().ToString('N'))"
$tempQaParent = Join-Path ([IO.Path]::GetTempPath()) $tempQaToken
$usingTempQa = [string]::IsNullOrWhiteSpace($QaInstallRoot) -and [string]::IsNullOrWhiteSpace($QaDataRoot)
if ([string]::IsNullOrWhiteSpace($QaInstallRoot)) {
    $QaInstallRoot = Join-Path $tempQaParent 'Programs\ChargePilot'
}
if ([string]::IsNullOrWhiteSpace($QaDataRoot)) {
    $QaDataRoot = Join-Path $tempQaParent 'Data\ChargePilot'
}
if ([string]::IsNullOrWhiteSpace($ReportPath)) {
    $ReportPath = Join-Path $repoRoot "artifacts\releases\$version\validation\installer-validation.json"
}

$PublishRoot = [IO.Path]::GetFullPath($PublishRoot)
$QaInstallRoot = [IO.Path]::GetFullPath($QaInstallRoot)
$QaDataRoot = [IO.Path]::GetFullPath($QaDataRoot)
$ReportPath = [IO.Path]::GetFullPath($ReportPath)

function Assert-ChargePilotRoot {
    param([Parameter(Mandatory = $true)][string]$Path, [Parameter(Mandatory = $true)][string]$Label)
    if ((Split-Path -Leaf ([IO.Path]::GetFullPath($Path).TrimEnd('\'))) -ne 'ChargePilot') {
        throw "$Label must end in a dedicated ChargePilot directory: $Path"
    }
}

Assert-ChargePilotRoot -Path $QaInstallRoot -Label 'QaInstallRoot'
Assert-ChargePilotRoot -Path $QaDataRoot -Label 'QaDataRoot'

$primaryInstallRoot = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Programs\ChargePilot'))
$primaryDataRoot = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'ChargePilot'))
if ([StringComparer]::OrdinalIgnoreCase.Equals($QaInstallRoot.TrimEnd('\'), $primaryInstallRoot.TrimEnd('\')) -or
    [StringComparer]::OrdinalIgnoreCase.Equals($QaDataRoot.TrimEnd('\'), $primaryDataRoot.TrimEnd('\'))) {
    throw 'QA roots cannot point to the primary live ChargePilot install or data directory.'
}

if (-not (Test-Path -LiteralPath $PublishRoot -PathType Container)) {
    throw "PublishRoot missing: $PublishRoot"
}
foreach ($required in @('ChargePilot.App.exe', 'ChargePilot.Engine.exe', 'publish-manifest.json')) {
    if (-not (Test-Path -LiteralPath (Join-Path $PublishRoot $required) -PathType Leaf)) {
        throw "PublishRoot missing '$required'."
    }
}

$installerScript = Join-Path $repoRoot 'installer\Install-ChargePilot.ps1'
$qaEngine = Join-Path $QaInstallRoot 'ChargePilot.Engine.exe'
$qaApp = Join-Path $QaInstallRoot 'ChargePilot.App.exe'
$isolatedMode = -not $AllowLivePrimaryDisruption

function Get-ProcessAtPath {
    param([Parameter(Mandatory = $true)][string]$Path)
    $normalized = [IO.Path]::GetFullPath($Path)
    $name = Split-Path -Leaf $normalized
    return @(Get-CimInstance Win32_Process -Filter "Name = '$name'" -ErrorAction SilentlyContinue | Where-Object {
        $_.ExecutablePath -and [StringComparer]::OrdinalIgnoreCase.Equals([IO.Path]::GetFullPath([string]$_.ExecutablePath), $normalized)
    })
}

function Wait-ProcessGone {
    param([Parameter(Mandatory = $true)][string]$Path, [int]$TimeoutSeconds = 15)
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        if (@(Get-ProcessAtPath -Path $Path).Count -eq 0) { return $true }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    return $false
}

function Stop-InstalledClient {
    param([Parameter(Mandatory = $true)][string]$InstallRoot)
    $app = Join-Path $InstallRoot 'ChargePilot.App.exe'
    $engine = Join-Path $InstallRoot 'ChargePilot.Engine.exe'

    # Stop UI first, then Agent gracefully.
    foreach ($process in @(Get-ProcessAtPath -Path $app)) {
        try {
            $proc = Get-Process -Id ([int]$process.ProcessId) -ErrorAction SilentlyContinue
            if ($null -ne $proc) { [void]$proc.CloseMainWindow() }
        }
        catch { }
    }
    if (-not (Wait-ProcessGone -Path $app -TimeoutSeconds 3)) {
        foreach ($process in @(Get-ProcessAtPath -Path $app)) {
            Stop-Process -Id ([int]$process.ProcessId) -Force -ErrorAction SilentlyContinue
        }
    }
    if (-not (Wait-ProcessGone -Path $app -TimeoutSeconds 5)) {
        throw "Tray client did not exit for '$InstallRoot'."
    }

    if (@(Get-ProcessAtPath -Path $engine).Count -gt 0) {
        $result = Start-Process -FilePath $engine -ArgumentList @('--shutdown') -WorkingDirectory $InstallRoot -WindowStyle Hidden -Wait -PassThru
        if ($result.ExitCode -ne 0 -and @(Get-ProcessAtPath -Path $engine).Count -gt 0) {
            throw "Bounded Agent shutdown failed for '$InstallRoot' (exit code $($result.ExitCode))."
        }
        if (-not (Wait-ProcessGone -Path $engine -TimeoutSeconds 12)) {
            throw "Agent did not exit for '$InstallRoot'."
        }
    }
}

function Invoke-Install {
    param(
        [Parameter(Mandatory = $true)][string]$InstallRoot,
        [Parameter(Mandatory = $true)][string]$DataRoot,
        [switch]$NoLaunch,
        [switch]$Isolated
    )
    $arguments = @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $installerScript,
        '-SourceRoot', $PublishRoot, '-InstallRoot', $InstallRoot,
        '-UserDataRoot', $DataRoot, '-SkipConfirmation'
    )
    if ($NoLaunch) { $arguments += '-NoLaunch' }
    if ($Isolated) { $arguments += '-Isolated' }
    & powershell.exe @arguments | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "Install failed for '$InstallRoot' with exit code $LASTEXITCODE."
    }
}

function Invoke-Uninstall {
    param(
        [Parameter(Mandatory = $true)][string]$InstallRoot,
        [switch]$PreserveUserData,
        [switch]$Isolated
    )
    $script = Join-Path $InstallRoot 'Uninstall-ChargePilot.ps1'
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $script, '-InstallRoot', $InstallRoot, '-SkipConfirmation')
    if ($PreserveUserData) { $arguments += '-PreserveUserData' }
    if ($Isolated) { $arguments += '-Isolated' }
    & powershell.exe @arguments | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "Uninstall failed for '$InstallRoot' with exit code $LASTEXITCODE."
    }
    if (Test-Path -LiteralPath $InstallRoot) {
        throw "Uninstall exited 0 but '$InstallRoot' still exists."
    }
}

$steps = [System.Collections.Generic.List[object]]::new()
$primaryExists = Test-Path -LiteralPath $primaryInstallRoot -PathType Container
$primaryRestored = $true
$primarySettingsSnapshot = $null

try {
    if (Test-Path -LiteralPath $QaInstallRoot) { Remove-Item -LiteralPath $QaInstallRoot -Recurse -Force }
    if (Test-Path -LiteralPath $QaDataRoot) { Remove-Item -LiteralPath $QaDataRoot -Recurse -Force }

    if ($AllowLivePrimaryDisruption -and $primaryExists) {
        $primarySettingsPath = Join-Path $primaryDataRoot 'settings.json'
        if (Test-Path -LiteralPath $primarySettingsPath -PathType Leaf) {
            $primarySettingsSnapshot = Read-Utf8Json -Path $primarySettingsPath
        }
        Stop-InstalledClient -InstallRoot $primaryInstallRoot
        $primaryRestored = $false
        $steps.Add([ordered]@{ name = 'stop-primary'; passed = $true; details = 'Explicitly authorized live primary stop completed (App then Agent).' })
    }
    else {
        $steps.Add([ordered]@{ name = 'live-protection-guard'; passed = $true; details = 'Isolated QA mode active: primary installation, Start Menu, HKCU Uninstall, and Scheduled Tasks are untouched.' })
    }

    # 1. Fresh install
    Invoke-Install -InstallRoot $QaInstallRoot -DataRoot $QaDataRoot -NoLaunch -Isolated:$isolatedMode
    $manifest = Read-Utf8Json -Path (Join-Path $QaInstallRoot 'install-manifest.json')
    $freshPassed = (Test-Path -LiteralPath $qaEngine) -and (Test-Path -LiteralPath $qaApp) -and ($manifest.version -eq $version) -and ($manifest.publisher -eq $publisher)
    $steps.Add([ordered]@{ name = 'fresh-install'; passed = $freshPassed; details = [ordered]@{ version = $manifest.version; publisher = $manifest.publisher; layout = $manifest.layout; isolated = $manifest.isolated } })

    # Seed user settings + sentinel to verify upgrade backup, pruning, and preservation
    Set-Content -LiteralPath (Join-Path $QaDataRoot 'validation-sentinel.txt') -Value 'preserve across repair and upgrade' -Encoding UTF8
    @{
        schemaVersion = 2
        settingsRevision = 1
        settings = @{
            guardianEnabled = $true
            startWithWindows = $false
            targetPercentage = 85
            boostStartPercentage = 0
            stopLeadPercentage = 0
            rechargeHysteresisPercentage = 5
        }
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $QaDataRoot 'settings.json') -Encoding UTF8

    # 2. Repair install
    Invoke-Install -InstallRoot $QaInstallRoot -DataRoot $QaDataRoot -NoLaunch -Isolated:$isolatedMode
    $repairPassed = (Test-Path -LiteralPath $qaEngine) -and (Test-Path -LiteralPath (Join-Path $QaDataRoot 'validation-sentinel.txt'))
    $steps.Add([ordered]@{ name = 'repair-preserves-data'; passed = $repairPassed; details = [ordered]@{ sentinelExists = (Test-Path -LiteralPath (Join-Path $QaDataRoot 'validation-sentinel.txt')) } })

    # 3. Upgrade + backup verification (also verify backup retention pruning <= 5)
    $manifestPath = Join-Path $QaInstallRoot 'install-manifest.json'
    for ($i = 1; $i -le 6; $i++) {
        $testManifest = Read-Utf8Json -Path $manifestPath
        $testManifest.version = '0.1.0'
        $testManifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
        Invoke-Install -InstallRoot $QaInstallRoot -DataRoot $QaDataRoot -NoLaunch -Isolated:$isolatedMode
    }
    $backupDirs = @(Get-ChildItem -LiteralPath (Join-Path $QaDataRoot 'install-backups') -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending)
    $latestBackupHasSettings = ($backupDirs.Count -gt 0) -and (Test-Path -LiteralPath (Join-Path $backupDirs[0].FullName 'settings.json') -PathType Leaf)
    $postUpgradeManifest = Read-Utf8Json -Path $manifestPath
    $upgradePassed = ($backupDirs.Count -eq 5) -and $latestBackupHasSettings -and ($postUpgradeManifest.startupEnabled -eq $false) -and (Test-Path -LiteralPath (Join-Path $QaDataRoot 'validation-sentinel.txt'))
    $steps.Add([ordered]@{ name = 'upgrade-backups-pruned-and-startup-preserved'; passed = $upgradePassed; details = [ordered]@{ backupCount = $backupDirs.Count; latestBackupHasSettings = $latestBackupHasSettings; startupEnabled = $postUpgradeManifest.startupEnabled } })

    # 4. Data-preserving uninstall
    Invoke-Uninstall -InstallRoot $QaInstallRoot -PreserveUserData -Isolated:$isolatedMode
    $preservePassed = (-not (Test-Path -LiteralPath $QaInstallRoot)) -and (Test-Path -LiteralPath $QaDataRoot) -and (Test-Path -LiteralPath (Join-Path $QaDataRoot 'validation-sentinel.txt'))
    $steps.Add([ordered]@{ name = 'preserve-user-data-uninstall'; passed = $preservePassed; details = [ordered]@{ installRootExists = (Test-Path -LiteralPath $QaInstallRoot); dataRootExists = (Test-Path -LiteralPath $QaDataRoot); sentinelExists = (Test-Path -LiteralPath (Join-Path $QaDataRoot 'validation-sentinel.txt')) } })

    # 5. Reinstall over preserved data
    Invoke-Install -InstallRoot $QaInstallRoot -DataRoot $QaDataRoot -NoLaunch -Isolated:$isolatedMode
    $reinstallPassed = (Test-Path -LiteralPath $qaEngine) -and (Test-Path -LiteralPath (Join-Path $QaDataRoot 'validation-sentinel.txt'))
    $steps.Add([ordered]@{ name = 'reinstall-after-preserve'; passed = $reinstallPassed; details = [ordered]@{ installRootExists = (Test-Path -LiteralPath $QaInstallRoot); sentinelExists = (Test-Path -LiteralPath (Join-Path $QaDataRoot 'validation-sentinel.txt')) } })

    # 6. Full removal uninstall
    Invoke-Uninstall -InstallRoot $QaInstallRoot -Isolated:$isolatedMode
    $fullRemovalPassed = (-not (Test-Path -LiteralPath $QaInstallRoot)) -and (-not (Test-Path -LiteralPath $QaDataRoot))
    $steps.Add([ordered]@{ name = 'full-removal-uninstall'; passed = $fullRemovalPassed; details = [ordered]@{ installRootExists = (Test-Path -LiteralPath $QaInstallRoot); dataRootExists = (Test-Path -LiteralPath $QaDataRoot) } })

    # 7. Restore primary install ONLY if explicitly authorized and disrupted
    if ($AllowLivePrimaryDisruption -and $primaryExists) {
        Invoke-Install -InstallRoot $primaryInstallRoot -DataRoot $primaryDataRoot
        $primaryRestored = $true
        $primaryManifestAfter = Read-Utf8Json -Path (Join-Path $primaryInstallRoot 'install-manifest.json')
        $expectedStartup = if ($null -ne $primarySettingsSnapshot -and $null -ne $primarySettingsSnapshot.settings) { [bool]$primarySettingsSnapshot.settings.startWithWindows } else { $true }
        $primaryPassed = ($primaryManifestAfter.version -eq $version) -and ($primaryManifestAfter.startupEnabled -eq $expectedStartup)
        $steps.Add([ordered]@{ name = 'restore-primary-install'; passed = $primaryPassed; details = [ordered]@{ version = $primaryManifestAfter.version; startupEnabled = $primaryManifestAfter.startupEnabled; expectedStartup = $expectedStartup } })
    }
}
finally {
    if (Test-Path -LiteralPath $QaInstallRoot) {
        try { Invoke-Uninstall -InstallRoot $QaInstallRoot -Isolated:$isolatedMode } catch { Write-Warning "QA cleanup failed: $($_.Exception.Message)" }
    }
    if ($usingTempQa -and (Test-Path -LiteralPath $tempQaParent)) {
        Remove-Item -LiteralPath $tempQaParent -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($AllowLivePrimaryDisruption -and -not $primaryRestored) {
        try { Invoke-Install -InstallRoot $primaryInstallRoot -DataRoot $primaryDataRoot } catch { Write-Warning "Primary reinstall recovery failed: $($_.Exception.Message)" }
    }
}

$failed = @($steps | Where-Object { -not $_.passed })
$report = [ordered]@{
    schemaVersion = 1
    product = 'ChargePilot'
    publisher = $publisher
    version = $version
    isolated = $isolatedMode
    generatedAtUtc = [DateTime]::UtcNow.ToString('o')
    publishRoot = $PublishRoot
    qaInstallRoot = $QaInstallRoot
    qaDataRoot = $QaDataRoot
    steps = @($steps)
    passed = ($failed.Count -eq 0)
    failedStepCount = $failed.Count
}
New-Item -ItemType Directory -Path (Split-Path -Parent $ReportPath) -Force | Out-Null
$report | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath $ReportPath -Encoding UTF8
if ($failed.Count -gt 0) {
    throw "Release install validation failed in $($failed.Count) step(s)."
}
Write-Host "Release install validation passed (isolated=$isolatedMode). Report: $ReportPath"
