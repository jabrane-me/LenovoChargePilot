[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$SourceRoot,
    [string]$InstallRoot = '',
    [string]$UserDataRoot = '',
    [switch]$NoLaunch,
    [switch]$NoStartup,
    [switch]$EnableStartup,
    [switch]$AllowDowngrade,
    [switch]$SkipConfirmation,
    [Alias('SkipShellIntegration')]
    [switch]$Isolated,
    [int]$StartupDelaySeconds = 2,
    [int]$RestartDelaySeconds = 5,
    [int]$MaximumRestartAttempts = 3
)

$ErrorActionPreference = 'Stop'
if ($NoStartup -and $EnableStartup) {
    throw 'NoStartup and EnableStartup cannot be combined.'
}

$repoRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
if ([string]::IsNullOrWhiteSpace($InstallRoot)) {
    $InstallRoot = Join-Path $env:LOCALAPPDATA 'Programs\ChargePilot'
}
if ([string]::IsNullOrWhiteSpace($UserDataRoot)) {
    $UserDataRoot = Join-Path $env:LOCALAPPDATA 'ChargePilot'
}
$SourceRoot = [IO.Path]::GetFullPath($SourceRoot)
$InstallRoot = [IO.Path]::GetFullPath($InstallRoot)
$UserDataRoot = [IO.Path]::GetFullPath($UserDataRoot)

$startMenuPrograms = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
$startMenuFolder = Join-Path $startMenuPrograms 'ChargePilot'
$looseShortcutPath = Join-Path $startMenuPrograms 'ChargePilot.lnk'
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\ChargePilot'
$appUserModelId = 'JabraneMerizak.ChargePilot'
$maxBackupCount = 5

function Read-Utf8Json {
    param([Parameter(Mandatory = $true)][string]$Path)
    $text = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($Path)).TrimStart([char]0xFEFF)
    return $text | ConvertFrom-Json
}

function Assert-SafeChargePilotRoot {
    param([Parameter(Mandatory = $true)][string]$Path, [Parameter(Mandatory = $true)][string]$Label)

    $resolved = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $leaf = Split-Path -Leaf $resolved
    if ([string]::IsNullOrWhiteSpace($leaf) -or $leaf -ne 'ChargePilot') {
        throw "$Label must end in a dedicated ChargePilot directory: $resolved"
    }
    $root = [IO.Path]::GetPathRoot($resolved).TrimEnd('\')
    if ($resolved -eq $root) {
        throw "$Label cannot be a filesystem root."
    }
}

function ConvertTo-TaskDuration {
    param([Parameter(Mandatory = $true)][int]$Seconds)
    if ($Seconds -lt 0) {
        throw 'Task Scheduler delays cannot be negative.'
    }
    $hours = [Math]::Floor($Seconds / 3600)
    $minutes = [Math]::Floor(($Seconds % 3600) / 60)
    $remainingSeconds = $Seconds % 60
    $duration = 'PT'
    if ($hours -gt 0) {
        $duration += "${hours}H"
    }
    if ($minutes -gt 0) {
        $duration += "${minutes}M"
    }
    if ($remainingSeconds -gt 0) {
        $duration += "${remainingSeconds}S"
    }
    if ($duration -eq 'PT') {
        $duration = 'PT0S'
    }
    return $duration
}

function Get-CurrentUserSidToken {
    $sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $token = ($sid.ToCharArray() | Where-Object { [Char]::IsLetterOrDigit($_) }) -join ''
    if ([string]::IsNullOrWhiteSpace($token)) {
        return 'current-user'
    }
    return $token
}

function Get-CurrentUserTaskName {
    return "ChargePilot.Agent.$(Get-CurrentUserSidToken)"
}

function Get-CurrentUserTrayTaskName {
    return "ChargePilot.Tray.$(Get-CurrentUserSidToken)"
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
    param([Parameter(Mandatory = $true)][string]$ExecutablePath, [int]$TimeoutSeconds = 10)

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
            return [pscustomobject]@{
                ExitCode = -1
                TimedOut = $true
                StdOut = ''
                StdErr = "Timed out after $TimeoutMilliseconds ms."
            }
        }
        [void][System.Threading.Tasks.Task]::WaitAll(@($stdoutTask, $stderrTask))
        return [pscustomobject]@{
            ExitCode = $process.ExitCode
            TimedOut = $false
            StdOut = $stdoutTask.Result
            StdErr = $stderrTask.Result
        }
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
        Write-Host "Closing ChargePilot tray client (PID $pidValue)..."
        try {
            $proc = Get-Process -Id $pidValue -ErrorAction SilentlyContinue
            if ($null -ne $proc) {
                [void]$proc.CloseMainWindow()
            }
        }
        catch {
            # Process may have already exited.
        }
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

    $running = @(Get-ProcessAtPath -ExecutablePath $ExecutablePath)
    if ($running.Count -eq 0) {
        return
    }
    Write-Host 'Requesting a graceful Agent shutdown so protection recovery can run...'
    $result = Invoke-CapturedProcess `
        -FilePath $ExecutablePath `
        -Arguments @('--shutdown') `
        -WorkingDirectory (Split-Path -Parent $ExecutablePath) `
        -TimeoutMilliseconds 15000
    if ($result.ExitCode -ne 0 -and @(Get-ProcessAtPath -ExecutablePath $ExecutablePath).Count -gt 0) {
        $detail = if (-not [string]::IsNullOrWhiteSpace($result.StdErr)) { $result.StdErr.Trim() } elseif (-not [string]::IsNullOrWhiteSpace($result.StdOut)) { $result.StdOut.Trim() } else { "exit code $($result.ExitCode)" }
        throw "The running Agent did not accept the bounded shutdown request ($detail); installation stopped before replacing binaries."
    }
    if (-not (Wait-ProcessGone -ExecutablePath $ExecutablePath -TimeoutSeconds 12)) {
        throw 'The Agent did not exit after its bounded shutdown window; installation stopped without terminating it.'
    }
}

function Resolve-EffectiveStartupEnabled {
    param(
        [Parameter(Mandatory = $true)][string]$DataRoot,
        [bool]$IsIsolated,
        [bool]$ForceNoStartup,
        [bool]$ForceEnableStartup
    )

    if ($IsIsolated) {
        return $false
    }
    if ($ForceNoStartup) {
        return $false
    }
    if ($ForceEnableStartup) {
        return $true
    }

    $settingsPath = Join-Path $DataRoot 'settings.json'
    if (Test-Path -LiteralPath $settingsPath -PathType Leaf) {
        try {
            $parsed = Read-Utf8Json -Path $settingsPath
            if ($null -ne $parsed.settings -and ($parsed.settings.PSObject.Properties.Name -contains 'startWithWindows')) {
                $existingPreference = [bool]$parsed.settings.startWithWindows
                Write-Host "Preserving existing Start with Windows preference from settings.json: $existingPreference"
                return $existingPreference
            }
        }
        catch {
            Write-Warning "Could not read startWithWindows from '$settingsPath'; defaulting to enabled."
        }
    }
    return $true
}

function Backup-UpgradeState {
    param(
        [Parameter(Mandatory = $true)][string]$DataRoot,
        [Parameter(Mandatory = $true)][string]$ExistingManifestPath,
        [int]$RetainCount = 5
    )

    $backupsParent = Join-Path $DataRoot 'install-backups'
    $sources = @(
        @{ Path = $ExistingManifestPath; Name = 'install-manifest.json' },
        @{ Path = (Join-Path $DataRoot 'settings.json'); Name = 'settings.json' },
        @{ Path = (Join-Path $DataRoot 'ui-preferences.json'); Name = 'ui-preferences.json' }
    ) | Where-Object { Test-Path -LiteralPath $_.Path -PathType Leaf }

    if ($sources.Count -gt 0) {
        $backupRoot = Join-Path $backupsParent ([DateTime]::UtcNow.ToString('yyyyMMddHHmmssfff'))
        New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
        foreach ($item in $sources) {
            Copy-Item -LiteralPath $item.Path -Destination (Join-Path $backupRoot $item.Name) -Force
        }
    }

    if (Test-Path -LiteralPath $backupsParent -PathType Container) {
        $staleBackups = @(Get-ChildItem -LiteralPath $backupsParent -Directory -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending |
            Select-Object -Skip $RetainCount)
        foreach ($stale in $staleBackups) {
            Remove-Item -LiteralPath $stale.FullName -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function Register-StartupTask {
    param(
        [Parameter(Mandatory = $true)][string]$ExecutablePath,
        [Parameter(Mandatory = $true)][string]$TaskName,
        [Parameter(Mandatory = $true)][AllowEmptyString()][string]$Arguments,
        [Parameter(Mandatory = $true)][string]$Description,
        [Parameter(Mandatory = $true)][int]$StartupDelaySeconds,
        [Parameter(Mandatory = $true)][int]$RestartDelaySeconds,
        [Parameter(Mandatory = $true)][int]$MaximumRestartAttempts
    )

    if ($StartupDelaySeconds -lt 0 -or $RestartDelaySeconds -le 0 -or $MaximumRestartAttempts -lt 0 -or $MaximumRestartAttempts -gt 10) {
        throw 'Startup delay, positive restart delay, and bounded restart count are invalid.'
    }
    $sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $escapedCommand = [System.Security.SecurityElement]::Escape($ExecutablePath)
    $escapedWorkingDirectory = [System.Security.SecurityElement]::Escape((Split-Path -Parent $ExecutablePath))
    $escapedArguments = [System.Security.SecurityElement]::Escape($Arguments)
    $escapedDescription = [System.Security.SecurityElement]::Escape($Description)
    $escapedUser = [System.Security.SecurityElement]::Escape($sid)
    $taskXml = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Author>$([System.Security.SecurityElement]::Escape($env:USERNAME))</Author>
    <Description>$escapedDescription</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <Delay>$(ConvertTo-TaskDuration -Seconds $StartupDelaySeconds)</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>$escapedUser</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <Hidden>true</Hidden>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>$escapedCommand</Command>
      <Arguments>$escapedArguments</Arguments>
      <WorkingDirectory>$escapedWorkingDirectory</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
"@
    $xmlPath = Join-Path ([IO.Path]::GetTempPath()) "ChargePilot.Task.$PID.$([Guid]::NewGuid().ToString('N')).xml"
    try {
        [IO.File]::WriteAllText(
            $xmlPath,
            $taskXml.TrimStart(),
            [Text.Encoding]::Unicode)
        $createResult = Invoke-CapturedProcess `
            -FilePath 'schtasks.exe' `
            -Arguments @('/Create', '/TN', $TaskName, '/XML', $xmlPath, '/F') `
            -WorkingDirectory ([IO.Path]::GetTempPath())
        if ($createResult.ExitCode -ne 0) {
            $detail = if (-not [string]::IsNullOrWhiteSpace($createResult.StdErr)) { $createResult.StdErr.Trim() } elseif (-not [string]::IsNullOrWhiteSpace($createResult.StdOut)) { $createResult.StdOut.Trim() } else { "exit code $($createResult.ExitCode)" }
            throw "Task Scheduler registration failed ($detail)."
        }
    }
    finally {
        Remove-Item -LiteralPath $xmlPath -Force -ErrorAction SilentlyContinue
    }
}

function Start-RegisteredStartupTask {
    param([Parameter(Mandatory = $true)][string]$TaskName)

    $runResult = Invoke-CapturedProcess `
        -FilePath 'schtasks.exe' `
        -Arguments @('/Run', '/TN', $TaskName) `
        -WorkingDirectory ([IO.Path]::GetTempPath())
    if ($runResult.ExitCode -ne 0) {
        $detail = if (-not [string]::IsNullOrWhiteSpace($runResult.StdErr)) { $runResult.StdErr.Trim() } else { "exit code $($runResult.ExitCode)" }
        throw "Could not start the per-user startup task '$TaskName' ($detail)."
    }
}

function Get-InstalledVersion {
    param([Parameter(Mandatory = $true)][string]$ManifestPath)
    if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        return $null
    }
    $manifest = Read-Utf8Json -Path $ManifestPath
    if (-not $manifest.version) {
        throw "Existing install manifest '$ManifestPath' has no version."
    }
    return [Version][string]$manifest.version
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

function Remove-StaleUninstallKeys {
    $uninstallRoot = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'
    if (Test-Path -LiteralPath $uninstallRoot) {
        foreach ($key in @(Get-ChildItem -LiteralPath $uninstallRoot -ErrorAction SilentlyContinue | Where-Object {
            $_.PSChildName -like 'ChargePilot*' -and $_.PSChildName -ne 'ChargePilot'
        })) {
            Remove-Item -LiteralPath $key.PSPath -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    $legacyKey = 'HKCU:\Software\ChargePilot'
    if (Test-Path -LiteralPath $legacyKey) {
        Remove-Item -LiteralPath $legacyKey -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Initialize-ShortcutShellHelper {
    if ('ChargePilotShortcutHelper' -as [type]) {
        return
    }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

public static class ChargePilotShortcutHelper
{
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr p;
        public IntPtr p2;
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        int GetCount(out uint cProps);
        int GetAt(uint iProp, out PropertyKey pkey);
        int GetValue(ref PropertyKey key, out PropVariant pv);
        int SetValue(ref PropertyKey key, ref PropVariant pv);
        int Commit();
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    public static void SetAppUserModelId(string shortcutPath, string appUserModelId)
    {
        Type shellLinkType = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"));
        object shellLink = Activator.CreateInstance(shellLinkType);
        try
        {
            IPersistFile persistFile = (IPersistFile)shellLink;
            persistFile.Load(shortcutPath, 2); // STGM_READWRITE

            IPropertyStore propertyStore = (IPropertyStore)shellLink;
            PropertyKey aumidKey = new PropertyKey
            {
                fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
                pid = 5
            };

            PropVariant propVar = new PropVariant
            {
                vt = 31, // VT_LPWSTR
                p = Marshal.StringToCoTaskMemUni(appUserModelId)
            };

            try
            {
                Marshal.ThrowExceptionForHR(propertyStore.SetValue(ref aumidKey, ref propVar));
                Marshal.ThrowExceptionForHR(propertyStore.Commit());
            }
            finally
            {
                PropVariantClear(ref propVar);
            }

            persistFile.Save(shortcutPath, true);
        }
        finally
        {
            Marshal.ReleaseComObject(shellLink);
        }
    }

    public static void NotifyShellAssociationsChanged()
    {
        SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
    }
}
'@
}

function New-StartMenuShortcuts {
    param(
        [Parameter(Mandatory = $true)][string]$InstalledAppPath,
        [Parameter(Mandatory = $true)][string]$InstalledUninstallerPath,
        [Parameter(Mandatory = $true)][string]$InstalledDirectory,
        [Parameter(Mandatory = $true)][string]$ProductName,
        [Parameter(Mandatory = $true)][string]$ProductDescription
    )

    if (Test-Path -LiteralPath $startMenuFolder) {
        Remove-Item -LiteralPath $startMenuFolder -Recurse -Force
    }
    if (Test-Path -LiteralPath $looseShortcutPath) {
        Remove-Item -LiteralPath $looseShortcutPath -Force
    }
    New-Item -ItemType Directory -Path $startMenuFolder -Force | Out-Null

    $appShortcutPath = Join-Path $startMenuFolder 'ChargePilot.lnk'
    $shell = New-Object -ComObject WScript.Shell
    try {
        $appShortcut = $shell.CreateShortcut($appShortcutPath)
        $appShortcut.TargetPath = $InstalledAppPath
        $appShortcut.WorkingDirectory = $InstalledDirectory
        $appShortcut.IconLocation = "$InstalledAppPath,0"
        $appShortcut.Description = "$ProductName - $ProductDescription"
        $appShortcut.Save()
        [Runtime.InteropServices.Marshal]::ReleaseComObject($appShortcut) | Out-Null

        $uninstallShortcut = $shell.CreateShortcut((Join-Path $startMenuFolder 'Uninstall ChargePilot.lnk'))
        $uninstallShortcut.TargetPath = (Get-Command powershell.exe).Source
        $uninstallShortcut.Arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$InstalledUninstallerPath`""
        $uninstallShortcut.WorkingDirectory = $InstalledDirectory
        $uninstallShortcut.IconLocation = "$InstalledAppPath,0"
        $uninstallShortcut.Description = 'Remove ChargePilot, including its settings, logs, and history'
        $uninstallShortcut.Save()
        [Runtime.InteropServices.Marshal]::ReleaseComObject($uninstallShortcut) | Out-Null
    }
    finally {
        [Runtime.InteropServices.Marshal]::ReleaseComObject($shell) | Out-Null
    }

    try {
        Initialize-ShortcutShellHelper
        [ChargePilotShortcutHelper]::SetAppUserModelId($appShortcutPath, $appUserModelId)
        [ChargePilotShortcutHelper]::NotifyShellAssociationsChanged()
    }
    catch {
        Write-Warning "Could not stamp AppUserModelID or notify shell for Start Menu indexing: $($_.Exception.Message)"
    }
}

Assert-SafeChargePilotRoot -Path $InstallRoot -Label 'InstallRoot'
Assert-SafeChargePilotRoot -Path $UserDataRoot -Label 'UserDataRoot'
foreach ($requiredName in @('ChargePilot.Engine.exe', 'ChargePilot.App.exe', 'publish-manifest.json')) {
    if (-not (Test-Path -LiteralPath (Join-Path $SourceRoot $requiredName) -PathType Leaf)) {
        throw "The source publish is missing '$requiredName'. Run scripts\publish.ps1 first."
    }
}
if (@(Get-ChildItem -LiteralPath $SourceRoot -Filter 'PowerBattery.dll' -Recurse -File -ErrorAction SilentlyContinue).Count -gt 0) {
    throw 'The source publish contains PowerBattery.dll; installation refuses to redistribute Lenovo binaries.'
}

$publishManifest = Read-Utf8Json -Path (Join-Path $SourceRoot 'publish-manifest.json')
$identity = $publishManifest.publisherIdentity
$publisher = if ($identity -and $identity.publisher) { [string]$identity.publisher } else { 'Jabrane Merizak' }
$author = if ($identity -and $identity.author) { [string]$identity.author } else { $publisher }
$company = if ($identity -and $identity.company) { [string]$identity.company } else { $publisher }
$product = if ($identity -and $identity.product) { [string]$identity.product } else { 'ChargePilot' }
$description = if ($identity -and $identity.description) { [string]$identity.description } else { 'Intelligent Battery Guardian' }
$copyright = if ($identity -and $identity.copyright) { [string]$identity.copyright } else { 'Copyright ' + [char]0x00A9 + ' 2026 ' + $publisher }
$signingStatus = if ($publishManifest.signing -and $publishManifest.signing.status) { [string]$publishManifest.signing.status } else { 'unsigned-prepared' }
$layoutKind = if ($publishManifest.singleFile -eq $true) { 'single-file' } else { 'shared-runtime' }

$incomingVersion = [Version][string]$publishManifest.version
$existingManifestPath = Join-Path $InstallRoot 'install-manifest.json'
$existingVersion = Get-InstalledVersion -ManifestPath $existingManifestPath
if ($null -ne $existingVersion -and $incomingVersion -lt $existingVersion -and -not $AllowDowngrade) {
    throw "Installed ChargePilot version $existingVersion is newer than $incomingVersion. Use -AllowDowngrade only for an intentional rollback."
}

if (-not $SkipConfirmation -and $null -ne $existingVersion) {
    $answer = Read-Host "Upgrade ChargePilot $existingVersion to $incomingVersion? Type YES to continue"
    if ($answer -cne 'YES') {
        throw 'Upgrade cancelled.'
    }
}

$uninstallerSourcePath = Join-Path $PSScriptRoot 'Uninstall-ChargePilot.ps1'
if (-not (Test-Path -LiteralPath $uninstallerSourcePath -PathType Leaf)) {
    $fallbackUninstaller = Join-Path $repoRoot 'installer\Uninstall-ChargePilot.ps1'
    if (Test-Path -LiteralPath $fallbackUninstaller -PathType Leaf) {
        $uninstallerSourcePath = $fallbackUninstaller
    }
    else {
        throw "Could not locate Uninstall-ChargePilot.ps1 next to '$PSCommandPath'."
    }
}

# Stop the tray UI BEFORE stopping the background Agent so the tray cannot
# emit disconnect noise or attempt to relaunch the Agent during replacement.
$enginePath = Join-Path $InstallRoot 'ChargePilot.Engine.exe'
$appPath = Join-Path $InstallRoot 'ChargePilot.App.exe'
Stop-UiProcess -ExecutablePath $appPath
Stop-AgentGracefully -ExecutablePath $enginePath

New-Item -ItemType Directory -Path $UserDataRoot -Force | Out-Null
if ($null -ne $existingVersion) {
    Backup-UpgradeState -DataRoot $UserDataRoot -ExistingManifestPath $existingManifestPath -RetainCount $maxBackupCount
}

$effectiveStartupEnabled = Resolve-EffectiveStartupEnabled `
    -DataRoot $UserDataRoot `
    -IsIsolated ([bool]$Isolated) `
    -ForceNoStartup ([bool]$NoStartup) `
    -ForceEnableStartup ([bool]$EnableStartup)

$parentRoot = Split-Path -Parent $InstallRoot
New-Item -ItemType Directory -Path $parentRoot -Force | Out-Null
$stagingRoot = Join-Path $parentRoot ("ChargePilot.staging.$PID.$([Guid]::NewGuid().ToString('N'))")
try {
    New-Item -ItemType Directory -Path $stagingRoot -Force | Out-Null
    Copy-Item -Path (Join-Path $SourceRoot '*') -Destination $stagingRoot -Recurse -Force
    Copy-Item -LiteralPath $uninstallerSourcePath -Destination (Join-Path $stagingRoot 'Uninstall-ChargePilot.ps1') -Force

    $agentTaskName = Get-CurrentUserTaskName
    $trayTaskName = Get-CurrentUserTrayTaskName
    $manifest = [ordered]@{
        schemaVersion = 1
        product = $product
        publisher = $publisher
        author = $author
        company = $company
        description = $description
        copyright = $copyright
        version = [string]$publishManifest.version
        layout = $layoutKind
        isolated = [bool]$Isolated
        installedAtUtc = [DateTime]::UtcNow.ToString('o')
        installRoot = $InstallRoot
        userDataRoot = $UserDataRoot
        startupTaskName = if ($Isolated) { $null } else { $agentTaskName }
        trayStartupTaskName = if ($Isolated) { $null } else { $trayTaskName }
        startupEnabled = [bool]$effectiveStartupEnabled
        nativeBackendRedistributed = $false
        signingStatus = $signingStatus
        appUserModelId = $appUserModelId
        displayIcon = "$(Join-Path $InstallRoot 'ChargePilot.App.exe'),0"
        startMenuFolder = if ($Isolated) { $null } else { $startMenuFolder }
    }
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $stagingRoot 'install-manifest.json') -Encoding UTF8

    if (-not $Isolated) {
        if (-not $effectiveStartupEnabled) {
            Remove-StartupTask -TaskName $agentTaskName
            Remove-StartupTask -TaskName $trayTaskName
        }
        else {
            Register-StartupTask `
                -ExecutablePath (Join-Path $InstallRoot 'ChargePilot.Engine.exe') `
                -TaskName $agentTaskName `
                -Arguments "--supervise --data-root `"$UserDataRoot`"" `
                -Description "ChargePilot per-user battery guardian supervisor; restart budget $MaximumRestartAttempts attempt(s) after $RestartDelaySeconds second(s)." `
                -StartupDelaySeconds $StartupDelaySeconds `
                -RestartDelaySeconds $RestartDelaySeconds `
                -MaximumRestartAttempts $MaximumRestartAttempts
            Register-StartupTask `
                -ExecutablePath (Join-Path $InstallRoot 'ChargePilot.App.exe') `
                -TaskName $trayTaskName `
                -Arguments '--startup' `
                -Description 'ChargePilot per-user tray client.' `
                -StartupDelaySeconds $StartupDelaySeconds `
                -RestartDelaySeconds $RestartDelaySeconds `
                -MaximumRestartAttempts $MaximumRestartAttempts
        }
    }

    $rollbackRoot = Join-Path $parentRoot ("ChargePilot.rollback.$PID.$([Guid]::NewGuid().ToString('N'))")
    if (Test-Path -LiteralPath $InstallRoot) {
        Move-Item -LiteralPath $InstallRoot -Destination $rollbackRoot
    }
    try {
        Move-Item -LiteralPath $stagingRoot -Destination $InstallRoot
    }
    catch {
        if (Test-Path -LiteralPath $InstallRoot) {
            Remove-Item -LiteralPath $InstallRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
        if (Test-Path -LiteralPath $rollbackRoot) {
            Move-Item -LiteralPath $rollbackRoot -Destination $InstallRoot -Force
        }
        throw
    }
    if (Test-Path -LiteralPath $rollbackRoot) {
        Remove-Item -LiteralPath $rollbackRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
catch {
    if (Test-Path -LiteralPath $stagingRoot) {
        Remove-Item -LiteralPath $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    throw
}

if (-not $Isolated) {
    New-StartMenuShortcuts `
        -InstalledAppPath (Join-Path $InstallRoot 'ChargePilot.App.exe') `
        -InstalledUninstallerPath (Join-Path $InstallRoot 'Uninstall-ChargePilot.ps1') `
        -InstalledDirectory $InstallRoot `
        -ProductName $product `
        -ProductDescription $description

    Remove-StaleUninstallKeys
    New-Item -Path $uninstallKey -Force | Out-Null
    $uninstallerPath = Join-Path $InstallRoot 'Uninstall-ChargePilot.ps1'
    $uninstallCommand = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$uninstallerPath`" -InstallRoot `"$InstallRoot`""
    # Unattended quiet uninstall preserves user data by default so silent tooling cannot wipe settings/logs.
    $quietUninstallCommand = "$uninstallCommand -SkipConfirmation -PreserveUserData"
    Set-ItemProperty -Path $uninstallKey -Name DisplayName -Value $product
    Set-ItemProperty -Path $uninstallKey -Name DisplayVersion -Value ([string]$publishManifest.version)
    Set-ItemProperty -Path $uninstallKey -Name Publisher -Value $publisher
    Set-ItemProperty -Path $uninstallKey -Name InstallLocation -Value $InstallRoot
    Set-ItemProperty -Path $uninstallKey -Name DisplayIcon -Value "$(Join-Path $InstallRoot 'ChargePilot.App.exe'),0"
    Set-ItemProperty -Path $uninstallKey -Name UninstallString -Value $uninstallCommand
    Set-ItemProperty -Path $uninstallKey -Name QuietUninstallString -Value $quietUninstallCommand
    Set-ItemProperty -Path $uninstallKey -Name NoModify -Value 1 -Type DWord
    Set-ItemProperty -Path $uninstallKey -Name NoRepair -Value 1 -Type DWord
    if (Test-Path -LiteralPath $InstallRoot) {
        $estimatedBytes = [double]((Get-ChildItem -LiteralPath $InstallRoot -File -Recurse | Measure-Object -Property Length -Sum).Sum)
        Set-ItemProperty -Path $uninstallKey -Name EstimatedSize -Value ([int][Math]::Ceiling($estimatedBytes / 1KB)) -Type DWord
    }
    Set-ItemProperty -Path $uninstallKey -Name InstallDate -Value ([DateTime]::Now.ToString('yyyyMMdd'))
}

if (-not $NoLaunch) {
    if ($effectiveStartupEnabled -and -not $Isolated) {
        Start-RegisteredStartupTask -TaskName $agentTaskName
        Start-Sleep -Milliseconds 500
        Start-RegisteredStartupTask -TaskName $trayTaskName
    }
    else {
        Start-Process -FilePath (Join-Path $InstallRoot 'ChargePilot.Engine.exe') -ArgumentList @('--supervise', '--data-root', $UserDataRoot) -WorkingDirectory $InstallRoot -WindowStyle Hidden
        Start-Sleep -Milliseconds 500
        Start-Process -FilePath (Join-Path $InstallRoot 'ChargePilot.App.exe') -ArgumentList @('--startup') -WorkingDirectory $InstallRoot
    }
}

Write-Host "ChargePilot $($publishManifest.version) installed ($layoutKind) at $InstallRoot"
Write-Host "User data remains at $UserDataRoot and is preserved across upgrades."
if ($Isolated) {
    Write-Host 'Isolated mode: Start Menu shortcuts, HKCU Uninstall registration, and Scheduled Tasks were not modified.'
}
Write-Host 'No Lenovo native binary was copied or redistributed.'
