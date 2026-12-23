# ChargePilot Installation & Lifecycle (`v0.3.0`)

ChargePilot is a self-contained x64 per-user Windows application. It requires
no administrator elevation, opens no console windows, never redistributes
Lenovo's `PowerBattery.dll`, and modifies no drivers, services, firmware, or
Windows power plans.

## Release Artifacts

`scripts\package-release.ps1` produces the unsigned release candidate under
`artifacts\releases\<version>\unsigned\`:

- `ChargePilot-Setup-<version>.exe` — slim trimmed native-Win32 setup bootstrapper
- `ChargePilot-<version>-win-x64.zip` — shared-runtime payload and installer scripts
- `publish-manifest.json` — version, publisher identity, layout, file SHA-256s, and signing state
- `RELEASE_NOTES.md` — package summary and signing posture
- `SHA256SUMS.txt` — SHA-256 verification sums for all release files

Signed releases are written separately to `artifacts\releases\<version>\signed\`
via `scripts\sign-release.ps1` (see [RELEASE_SIGNING.md](RELEASE_SIGNING.md)).

## Building & Packaging

```powershell
# Publish shared self-contained win-x64 binaries to artifacts\publish\win-x64
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\publish.ps1 -Configuration Release

# Build ChargePilot-Setup-<version>.exe and archive
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\package-release.ps1 -Configuration Release
```

## Installing, Repairing & Upgrading

### Setup Bootstrapper (`ChargePilot-Setup-<version>.exe`)

Double-click `ChargePilot-Setup-<version>.exe` for interactive installation
with a native Windows progress dialog, single-instance guard, and detailed
error logging (`%TEMP%\ChargePilot-Setup-<timestamp>.log` on failure).

Supported CLI flags:

```text
--silent, /S             Unattended install without dialogs
--no-launch              Do not start ChargePilot after installing
--no-startup             Disable Windows startup tasks
--enable-startup         Enable Windows startup tasks
--install-root <path>    Install to a custom ChargePilot directory
--data-root <path>       Store user data in a custom ChargePilot directory
--allow-downgrade        Permit installing an older version over a newer one
--help, -?, /?           Display usage information
```

### Direct Script Installation

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass `
  -File .\installer\Install-ChargePilot.ps1 `
  -SourceRoot .\artifacts\publish\win-x64
```

### Default Per-User Footprint

- **Binaries (shared self-contained runtime):** `%LOCALAPPDATA%\Programs\ChargePilot\`
- **User data (settings, runtime journal, UI prefs, logs, backups):** `%LOCALAPPDATA%\ChargePilot\`
- **Start Menu folder:** `%APPDATA%\Microsoft\Windows\Start Menu\Programs\ChargePilot\`
  - `ChargePilot.lnk` (stamped with `System.AppUserModel.ID = JabraneMerizak.ChargePilot` + `SHChangeNotify` for immediate Windows Start Search indexing)
  - `Uninstall ChargePilot.lnk`
- **Task Scheduler tasks (when `startWithWindows` is enabled):**
  - `ChargePilot.Agent.<current-user-SID-token>` (`--supervise --data-root ...`, hidden)
  - `ChargePilot.Tray.<current-user-SID-token>` (`--startup`, hidden)
- **Apps & Features registration:** `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\ChargePilot`

### Upgrade & Repair Guarantees

- **Process shutdown order:** Closes `ChargePilot.App.exe` gracefully first,
  then requests bounded graceful shutdown (`--shutdown`) of
  `ChargePilot.Engine.exe` so protection recovery runs cleanly.
- **Preserves `startWithWindows` preference:** On upgrade, if
  `%LOCALAPPDATA%\ChargePilot\settings.json` exists and neither `-NoStartup`
  nor `-EnableStartup` was explicitly forced, the installer preserves the
  user's saved `startWithWindows` setting instead of silently re-registering
  disabled tasks.
- **Atomic swap & pruned backups:** Backs up `install-manifest.json`,
  `settings.json`, and `ui-preferences.json` into `install-backups\` and prunes
  older folders to retain only the **5 most recent** backups. Swaps binaries
  atomically via staging/rollback directories.
- **Isolated QA mode (`-Isolated` / `-SkipShellIntegration`):** Installs into
  temporary directories without touching Start Menu shortcuts, HKCU Uninstall
  registry, or Task Scheduler.

## Uninstalling

### Interactive Uninstall (Default Full Removal)

Run **Uninstall ChargePilot** from the Start Menu, Apps & Features, or:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass `
  -File "$env:LOCALAPPDATA\Programs\ChargePilot\Uninstall-ChargePilot.ps1"
```

After one explicit confirmation (`YES`), uninstall synchronously:

1. Removes owned Task Scheduler tasks first (`ChargePilot.Agent.<SID>` and `ChargePilot.Tray.<SID>`).
2. Closes `ChargePilot.App.exe`, then gracefully stops `ChargePilot.Engine.exe`.
3. Removes Start Menu shortcuts (including any orphaned `ProgramData` shortcut that specifically targets `$InstallRoot\ChargePilot.App.exe` if writable) and HKCU Uninstall registration.
4. Deletes `$InstallRoot`, staging/rollback leftovers, and `%LOCALAPPDATA%\ChargePilot` (unless `-PreserveUserData` was passed).
5. Runs a complete-removal verification audit and returns the real exit code (showing a native error dialog on interactive failure).

### Preserving User Data & Quiet Uninstall

- Pass `-PreserveUserData` to keep `%LOCALAPPDATA%\ChargePilot` (settings, logs, history).
- `QuietUninstallString` in Apps & Features runs with `-SkipConfirmation -PreserveUserData` so unattended tooling never silently wipes user settings or logs. Pass `-SkipConfirmation -RemoveUserData` only for intentional silent full removal.

## Automated Validation & Performance

```powershell
# 100% isolated install / repair / upgrade / backup-pruning / uninstall validation (zero live disruption)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\validate-release-install.ps1

# Warm CPU/memory sampling against a running ChargePilot instance
powershell.exe -NoProfile -ExecutionPolicy Bypass `
  -File .\scripts\measure-performance.ps1 `
  -WarmupSeconds 30 -SampleSeconds 90 -IntervalSeconds 5
```
