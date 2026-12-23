[CmdletBinding()]
param(
    [string]$InstallRoot = '',
    [switch]$PreserveUserData,
    # Interactive uninstall removes user data by default after explicit
    # confirmation. QuietUninstallString passes -SkipConfirmation
    # -PreserveUserData; pass -RemoveUserData to force full data removal in
    # silent mode.
    [switch]$RemoveUserData,
    [switch]$SkipConfirmation,
    [Alias('SkipShellIntegration')]
    [switch]$Isolated,
    [switch]$ChildProcess,
    [string]$LogFile = ''
)

$ErrorActionPreference = 'Stop'
if ($PreserveUserData -and $RemoveUserData) {
    throw 'PreserveUserData and RemoveUserData cannot be combined.'
}

if ([string]::IsNullOrWhiteSpace($InstallRoot)) {
    $InstallRoot = $PSScriptRoot
}
$InstallRoot = [IO.Path]::GetFullPath($InstallRoot)
$defaultUserDataRoot = Join-Path $env:LOCALAPPDATA 'ChargePilot'
$startMenuPrograms = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
$startMenuFolder = Join-Path $startMenuPrograms 'ChargePilot'
$looseShortcutPath = Join-Path $startMenuPrograms 'ChargePilot.lnk'
$uninstallRoot = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'
$uninstallKey = Join-Path $uninstallRoot 'ChargePilot'
$legacyRegistryKey = 'HKCU:\Software\ChargePilot'
$removeUserData = -not $PreserveUserData

function Read-Utf8Json {
    param([Parameter(Mandatory = $true)][string]$Path)
    $text = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($Path)).TrimStart([char]0xFEFF)
    return $text | ConvertFrom-Json
}

function Write-UninstallLog {
    param([Parameter(Mandatory = $true)][string]$Message)
    if (-not [string]::IsNullOrWhiteSpace($LogFile)) {
        Add-Content -LiteralPath $LogFile -Value $Message -Encoding UTF8 -ErrorAction SilentlyContinue
    }
    Write-Host $Message
}

function Show-NativeErrorDialog {
    param(
        [Parameter(Mandatory = $true)][string]$Title,
        [Parameter(Mandatory = $true)][string]$Message
    )
    try {
        if (-not ('ChargePilotUninstallDialog' -as [type])) {
            Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class ChargePilotUninstallDialog
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    public static void ShowError(string title, string message)
    {
        MessageBoxW(IntPtr.Zero, message, title, 0x00010010); // MB_OK | MB_ICONERROR | MB_SETFOREGROUND
    }
}
'@
        }
        [ChargePilotUninstallDialog]::ShowError($Title, $Message)
    }
    catch {
        # Best-effort UI notification only.
    }
}

function Assert-SafeChargePilotRoot {
    param([Parameter(Mandatory = $true)][string]$Path)
    $resolved = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    if ((Split-Path -Leaf $resolved) -ne 'ChargePilot') {
        throw "Path must end in a dedicated ChargePilot directory: $resolved"
    }
    if ($resolved -eq [IO.Path]::GetPathRoot($resolved).TrimEnd('\')) {
        throw 'ChargePilot path cannot be a filesystem root.'
    }
}

function Read-InstallManifestSafe {
    $manifestPath = Join-Path $InstallRoot 'install-manifest.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        return $null
    }
    try {
        return Read-Utf8Json -Path $manifestPath
    }
    catch {
        Write-UninstallLog 'Warning: Could not parse install-manifest.json; using default per-user locations.'
        return $null
    }
}

function Resolve-RecordedUserDataRoot {
    param([object]$Manifest)
    if ($null -ne $Manifest -and $Manifest.userDataRoot) {
        $recorded = [IO.Path]::GetFullPath([string]$Manifest.userDataRoot)
        $recordedRoot = [IO.Path]::GetPathRoot($recorded).TrimEnd('\')
        if ((Split-Path -Leaf $recorded) -eq 'ChargePilot' -and $recorded -ne $recordedRoot) {
            return $recorded
        }
    }
    return $defaultUserDataRoot
}

function Get-CurrentUserSidToken {
    $sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $token = ($sid.ToCharArray() | Where-Object { [Char]::IsLetterOrDigit($_) }) -join ''
    if ([string]::IsNullOrWhiteSpace($token)) {
        return 'current-user'
    }
    return $token
}

function Get-OwnedStartupTaskNames {
    param([object]$Manifest)
    $names = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $token = Get-CurrentUserSidToken
    [void]$names.Add("ChargePilot.Agent.$token")
    [void]$names.Add("ChargePilot.Tray.$token")
    if ($null -ne $Manifest) {
        if ($Manifest.startupTaskName) {
            [void]$names.Add([string]$Manifest.startupTaskName)
        }
        if ($Manifest.trayStartupTaskName) {
            [void]$names.Add([string]$Manifest.trayStartupTaskName)
        }
    }
    return @($names)
}

function Get-ProcessAtPath {
    param([Parameter(Mandatory = $true)][string]$ExecutablePath)
    $normalized = [IO.Path]::GetFullPath($ExecutablePath)
    $name = Split-Path -Leaf $normalized
    $processes = @(Get-CimInstance Win32_Process -Filter "Name = '$name'" -ErrorAction SilentlyContinue)
    return @($processes | Where-Object {
        $_.ExecutablePath -and
        [StringComparer]::OrdinalIgnoreCase.Equals([IO.Path]::GetFullPath([string]$_.ExecutablePath), $normalized)
    })
}

function Wait-ProcessGone {
    param([Parameter(Mandatory = $true)][string]$ExecutablePath, [int]$TimeoutSeconds = 12)
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        if (@(Get-ProcessAtPath -ExecutablePath $ExecutablePath).Count -eq 0) {
            return $true
        }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    return $false
}

function Invoke-CapturedProcess {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [Parameter(Mandatory = $true)][string]$WorkingDirectory,
        [int]$TimeoutMilliseconds = 15000
    )

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.WorkingDirectory = $WorkingDirectory
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.Arguments = ($Arguments | ForEach-Object {
        if ($_ -match '[\s"]') { '"' + ($_.Replace('"', '\"')) + '"' } else { $_ }
    }) -join ' '

    $process = [System.Diagnostics.Process]::Start($psi)
    if ($null -eq $process) {
        throw "Could not start '$FilePath'."
    }
    try {
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutMilliseconds)) {
            try { $process.Kill() } catch { }
            return [pscustomobject]@{ ExitCode = -1; StdOut = ''; StdErr = "Timed out after $TimeoutMilliseconds ms." }
        }
        [void][System.Threading.Tasks.Task]::WaitAll(@($stdoutTask, $stderrTask))
        return [pscustomobject]@{ ExitCode = $process.ExitCode; StdOut = $stdoutTask.Result; StdErr = $stderrTask.Result }
    }
    finally {
        $process.Dispose()
    }
}

function Stop-UiProcess {
    param([Parameter(Mandatory = $true)][string]$ExecutablePath)
    $running = @(Get-ProcessAtPath -ExecutablePath $ExecutablePath)
    if ($running.Count -eq 0) {
        return
    }
    foreach ($procInfo in $running) {
        $pidValue = [int]$procInfo.ProcessId
        Write-UninstallLog "Closing ChargePilot tray client (PID $pidValue)..."
        try {
            $proc = Get-Process -Id $pidValue -ErrorAction SilentlyContinue
            if ($null -ne $proc) {
                [void]$proc.CloseMainWindow()
            }
        }
        catch { }
    }
    if (Wait-ProcessGone -ExecutablePath $ExecutablePath -TimeoutSeconds 3) {
        return
    }
    foreach ($procInfo in @(Get-ProcessAtPath -ExecutablePath $ExecutablePath)) {
        Stop-Process -Id ([int]$procInfo.ProcessId) -Force -ErrorAction SilentlyContinue
    }
    if (-not (Wait-ProcessGone -ExecutablePath $ExecutablePath -TimeoutSeconds 5)) {
        throw "The ChargePilot tray client at '$ExecutablePath' did not exit."
    }
}

function Stop-AgentGracefully {
    param([Parameter(Mandatory = $true)][string]$ExecutablePath)
    if (@(Get-ProcessAtPath -ExecutablePath $ExecutablePath).Count -eq 0) {
        return
    }
    Write-UninstallLog 'Requesting a graceful Agent shutdown...'
    $result = Invoke-CapturedProcess `
        -FilePath $ExecutablePath `
        -Arguments @('--shutdown') `
        -WorkingDirectory (Split-Path -Parent $ExecutablePath) `
        -TimeoutMilliseconds 15000
    if ($result.ExitCode -ne 0 -and @(Get-ProcessAtPath -ExecutablePath $ExecutablePath).Count -gt 0) {
        $detail = if (-not [string]::IsNullOrWhiteSpace($result.StdErr)) { $result.StdErr.Trim() } elseif (-not [string]::IsNullOrWhiteSpace($result.StdOut)) { $result.StdOut.Trim() } else { "exit code $($result.ExitCode)" }
        throw "The Agent did not accept the bounded shutdown request ($detail)."
    }
    if (-not (Wait-ProcessGone -ExecutablePath $ExecutablePath -TimeoutSeconds 12)) {
        throw 'The Agent did not exit after its bounded shutdown window; uninstall stopped without terminating it.'
    }
}

function Remove-StartupTask {
    param([Parameter(Mandatory = $true)][string]$TaskName)

    $deleteResult = Invoke-CapturedProcess `
        -FilePath 'schtasks.exe' `
        -Arguments @('/Delete', '/TN', $TaskName, '/F') `
        -WorkingDirectory ([IO.Path]::GetTempPath())
    if ($deleteResult.ExitCode -eq 0) {
        return
    }
    $queryResult = Invoke-CapturedProcess `
        -FilePath 'schtasks.exe' `
        -Arguments @('/Query', '/TN', $TaskName) `
        -WorkingDirectory ([IO.Path]::GetTempPath())
    if ($queryResult.ExitCode -eq 0) {
        $detail = if (-not [string]::IsNullOrWhiteSpace($deleteResult.StdErr)) { $deleteResult.StdErr.Trim() } else { "exit code $($deleteResult.ExitCode)" }
        throw "Could not remove the per-user startup task '$TaskName' ($detail)."
    }
}

function Remove-PathWithRetry {
    param([Parameter(Mandatory = $true)][string]$Path, [int]$Attempts = 5)
    if (-not (Test-Path -LiteralPath $Path)) {
        return
    }
    for ($i = 1; $i -le $Attempts; $i++) {
        try {
            Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction Stop
            return
        }
        catch {
            if ($i -eq $Attempts) {
                throw
            }
            Start-Sleep -Milliseconds 300
        }
    }
}

function Remove-StaleChargePilotRegistryKeys {
    if (Test-Path -LiteralPath $uninstallKey) {
        Remove-Item -LiteralPath $uninstallKey -Recurse -Force
    }
    if (Test-Path -LiteralPath $legacyRegistryKey) {
        Remove-Item -LiteralPath $legacyRegistryKey -Recurse -Force
    }
    if (Test-Path -LiteralPath $uninstallRoot) {
        foreach ($key in @(Get-ChildItem -LiteralPath $uninstallRoot -ErrorAction SilentlyContinue | Where-Object {
            $_.PSChildName -like 'ChargePilot*'
        })) {
            Remove-Item -LiteralPath $key.PSPath -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function Remove-OrphanedProgramDataShortcutsIfOwned {
    param([Parameter(Mandatory = $true)][string]$ExpectedTargetExe)

    $commonPrograms = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs'
    $candidateShortcuts = @(
        (Join-Path $commonPrograms 'ChargePilot.lnk'),
        (Join-Path $commonPrograms 'ChargePilot\ChargePilot.lnk')
    )
    $existing = @($candidateShortcuts | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
    if ($existing.Count -eq 0) {
        return
    }

    $normalizedExpected = [IO.Path]::GetFullPath($ExpectedTargetExe)
    $shell = New-Object -ComObject WScript.Shell
    try {
        foreach ($lnkPath in $existing) {
            try {
                $sc = $shell.CreateShortcut($lnkPath)
                $target = [string]$sc.TargetPath
                [Runtime.InteropServices.Marshal]::ReleaseComObject($sc) | Out-Null
                if (-not [string]::IsNullOrWhiteSpace($target) -and
                    [StringComparer]::OrdinalIgnoreCase.Equals([IO.Path]::GetFullPath($target), $normalizedExpected)) {
                    Remove-Item -LiteralPath $lnkPath -Force -ErrorAction Stop
                    Write-UninstallLog "Removed orphaned shortcut: $lnkPath"
                }
            }
            catch {
                Write-UninstallLog "Note: Could not remove orphaned all-users shortcut '$lnkPath' without elevation ($($_.Exception.Message))."
            }
        }
        $commonFolder = Join-Path $commonPrograms 'ChargePilot'
        if ((Test-Path -LiteralPath $commonFolder -PathType Container) -and
            @(Get-ChildItem -LiteralPath $commonFolder -Force -ErrorAction SilentlyContinue).Count -eq 0) {
            try {
                Remove-Item -LiteralPath $commonFolder -Force -ErrorAction Stop
            }
            catch { }
        }
    }
    finally {
        [Runtime.InteropServices.Marshal]::ReleaseComObject($shell) | Out-Null
    }
}

function Invoke-SelfCopyAndWait {
    param([bool]$IsIsolated)

    $tempDir = [IO.Path]::GetTempPath()
    $token = "$PID.$([Guid]::NewGuid().ToString('N'))"
    $temporaryScript = Join-Path $tempDir "ChargePilot.Uninstall.$token.ps1"
    $temporaryLog = Join-Path $tempDir "ChargePilot.Uninstall.$token.log"
    Copy-Item -LiteralPath $PSCommandPath -Destination $temporaryScript -Force

    # Leave InstallRoot so this parent process does not hold a directory lock
    # while the child deletes InstallRoot.
    Set-Location $tempDir

    $arguments = @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass',
        '-File', ('"{0}"' -f $temporaryScript),
        '-InstallRoot', ('"{0}"' -f $InstallRoot),
        '-LogFile', ('"{0}"' -f $temporaryLog),
        '-ChildProcess'
    )
    if ($RemoveUserData) { $arguments += '-RemoveUserData' }
    if ($SkipConfirmation) { $arguments += '-SkipConfirmation' }
    if ($PreserveUserData) { $arguments += '-PreserveUserData' }
    if ($IsIsolated) { $arguments += '-Isolated' }

    try {
        $child = Start-Process -FilePath 'powershell.exe' -ArgumentList $arguments -WorkingDirectory $tempDir -WindowStyle Hidden -Wait -PassThru
        $logLines = if (Test-Path -LiteralPath $temporaryLog -PathType Leaf) {
            @(Get-Content -LiteralPath $temporaryLog -ErrorAction SilentlyContinue)
        }
        else {
            @()
        }
        foreach ($line in $logLines) {
            Write-Host $line
        }
        if ($child.ExitCode -ne 0) {
            $errLine = ($logLines | Where-Object { $_ -like 'ERROR:*' } | Select-Object -Last 1)
            $summary = if ($errLine) { $errLine.Substring(6).Trim() } else { "ChargePilot uninstall failed with exit code $($child.ExitCode)." }
            if (-not $SkipConfirmation) {
                Show-NativeErrorDialog -Title 'ChargePilot Uninstall Failed' -Message $summary
            }
            else {
                [Console]::Error.WriteLine($summary)
            }
            exit $child.ExitCode
        }
        exit 0
    }
    finally {
        Remove-Item -LiteralPath $temporaryLog -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $temporaryScript -Force -ErrorAction SilentlyContinue
    }
}

Assert-SafeChargePilotRoot -Path $InstallRoot
$manifest = Read-InstallManifestSafe
$effectiveIsolated = [bool]$Isolated -or ($null -ne $manifest -and $manifest.isolated -eq $true)
$userDataRoot = Resolve-RecordedUserDataRoot -Manifest $manifest

if (-not $ChildProcess) {
    if (-not $SkipConfirmation) {
        $prompt = if ($removeUserData) {
            'Uninstall ChargePilot? This removes binaries, startup tasks, shortcuts, registry entries, AND all user data (settings, logs, history, diagnostics). Pass -PreserveUserData to keep user data. Type YES to continue'
        }
        else {
            'Uninstall ChargePilot binaries, startup tasks, shortcuts, and registry entries while preserving user data? Type YES to continue'
        }
        $answer = Read-Host $prompt
        if ($answer -cne 'YES') {
            throw 'Uninstall cancelled.'
        }
    }
    Invoke-SelfCopyAndWait -IsIsolated $effectiveIsolated
}

try {
    $ownedTaskNames = Get-OwnedStartupTaskNames -Manifest $manifest
    $enginePath = Join-Path $InstallRoot 'ChargePilot.Engine.exe'
    $appPath = Join-Path $InstallRoot 'ChargePilot.App.exe'

    # 1. Remove scheduled tasks FIRST so Task Scheduler cannot relaunch processes during teardown.
    if (-not $effectiveIsolated) {
        foreach ($taskName in $ownedTaskNames) {
            Remove-StartupTask -TaskName $taskName
        }
    }

    # 2. Close tray UI BEFORE stopping the background Agent cleanly.
    Stop-UiProcess -ExecutablePath $appPath
    Stop-AgentGracefully -ExecutablePath $enginePath

    # 3. Remove Start Menu shortcuts and HKCU uninstall registration.
    if (-not $effectiveIsolated) {
        if (Test-Path -LiteralPath $startMenuFolder) {
            Remove-PathWithRetry -Path $startMenuFolder
        }
        if (Test-Path -LiteralPath $looseShortcutPath) {
            Remove-Item -LiteralPath $looseShortcutPath -Force
        }
        Remove-OrphanedProgramDataShortcutsIfOwned -ExpectedTargetExe $appPath
        Remove-StaleChargePilotRegistryKeys
    }

    # 4. Remove installation binaries and any temporary staging/rollback directories.
    Remove-PathWithRetry -Path $InstallRoot
    $programsRoot = Split-Path -Parent $InstallRoot
    if ((Split-Path -Leaf $programsRoot) -eq 'Programs' -and (Test-Path -LiteralPath $programsRoot)) {
        foreach ($temporaryInstallDirectory in @(Get-ChildItem -LiteralPath $programsRoot -Directory -ErrorAction SilentlyContinue | Where-Object {
            $_.Name -like 'ChargePilot.staging.*' -or $_.Name -like 'ChargePilot.rollback.*'
        })) {
            Remove-Item -LiteralPath $temporaryInstallDirectory.FullName -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    # 5. Remove recorded user data unless explicitly preserved.
    if ($removeUserData) {
        Assert-SafeChargePilotRoot -Path $userDataRoot
        Remove-PathWithRetry -Path $userDataRoot
    }

    # 6. Clean up older orphaned temp uninstall scripts (never deleting our own running script mid-flight).
    $currentScriptFullPath = [IO.Path]::GetFullPath($PSCommandPath)
    foreach ($temporaryScript in @(Get-ChildItem -LiteralPath ([IO.Path]::GetTempPath()) -Filter 'ChargePilot.Uninstall.*.ps1' -File -ErrorAction SilentlyContinue)) {
        if (-not [StringComparer]::OrdinalIgnoreCase.Equals([IO.Path]::GetFullPath($temporaryScript.FullName), $currentScriptFullPath)) {
            Remove-Item -LiteralPath $temporaryScript.FullName -Force -ErrorAction SilentlyContinue
        }
    }

    # 7. Complete-removal verification audit.
    $remaining = [System.Collections.Generic.List[string]]::new()
    if (Test-Path -LiteralPath $InstallRoot) {
        $remaining.Add($InstallRoot)
    }
    if (-not $effectiveIsolated) {
        foreach ($path in @($startMenuFolder, $looseShortcutPath, $uninstallKey, $legacyRegistryKey)) {
            if (Test-Path -LiteralPath $path) {
                $remaining.Add($path)
            }
        }
        foreach ($taskName in $ownedTaskNames) {
            $queryResult = Invoke-CapturedProcess `
                -FilePath 'schtasks.exe' `
                -Arguments @('/Query', '/TN', $taskName) `
                -WorkingDirectory ([IO.Path]::GetTempPath())
            if ($queryResult.ExitCode -eq 0) {
                $remaining.Add("Scheduled task '$taskName'")
            }
        }
    }
    if ($removeUserData -and (Test-Path -LiteralPath $userDataRoot)) {
        $remaining.Add($userDataRoot)
    }
    if (@(Get-ProcessAtPath -ExecutablePath $enginePath).Count -gt 0 -or @(Get-ProcessAtPath -ExecutablePath $appPath).Count -gt 0) {
        $remaining.Add('ChargePilot process(es)')
    }
    if ($remaining.Count -gt 0) {
        throw "ChargePilot complete-removal audit failed: $($remaining -join '; ')"
    }

    if ($removeUserData) {
        Write-UninstallLog 'ChargePilot was fully uninstalled: no ChargePilot-owned files, tasks, shortcuts, processes, or registry entries remain.'
    }
    else {
        Write-UninstallLog 'ChargePilot binaries, tasks, shortcuts, and registry entries were removed; user data was preserved.'
    }
    exit 0
}
catch {
    Write-UninstallLog "ERROR: $($_.Exception.Message)"
    exit 1
}
