# ChargePilot

**Intelligent Battery Guardian** for the Lenovo IdeaPad Gaming 3 15ACH6.

ChargePilot is a quiet, native Windows 11 tray utility and background guardian
that orchestrates Lenovo's native charging modes (`Normal = 0`,
`Conservation = 1`, `Rapid = 2`) directly through the installed, Lenovo-signed
x64 `PowerBattery.dll` — with zero Lenovo Vantage UI automation, zero driver or
firmware changes, and zero redistribution of Lenovo binaries.

## Why ChargePilot Exists

Lenovo Conservation Mode caps charging around 55–60%. When you occasionally need
more battery capacity (e.g., 75–85%), manually disabling Conservation risks
forgetting and letting the battery reach 100%, which on this hardware has caused
severe 0%/missing-battery lockouts. ChargePilot automates temporary charge
sessions above Conservation, directly verifies every mode transition via native
read-back, restores Conservation at your configured target, holds Conservation
across sleep/restarts until recharge hysteresis is reached, and protects the
battery even if the laptop sleeps mid-boost.

## Key Capabilities (`v0.3.0`)

- **Direct native mode control (`ChargePilot.Lenovo`):** Resolves the uniquely
  newest compatible Lenovo-signed x64 `PowerBattery.dll` at runtime and verifies
  every write with direct native read-back.
- **Process-isolated Guardian Agent (`ChargePilot.Engine`):** Runs silently as a
  per-user `WinExe` background supervisor + worker with a single-instance mutex,
  per-user named-pipe IPC (`PipeOptions.CurrentUserOnly`), atomic JSON state
  persistence, corrupt-file quarantine, and monotonic heartbeat monitoring.
- **OS Suspend Protection (`PBT_APMSUSPEND`):** Intercepts Windows sleep / lid
  close while a temporary boost is active and synchronously restores
  Conservation before suspend completes.
- **Sleep Safely & Optional Idle-Sleep Inhibition:** One-click **Sleep safely**
  verifies Conservation before requesting normal Windows sleep; optional
  `PreventSleepWhileBoostCharging` uses process-scoped `PowerCreateRequest`
  during active AC boost without altering Windows power plans.
- **Rich Read-Only Hardware Telemetry (`ChargePilot.Telemetry`):** Reads battery
  level, AC/charging status, live charge/discharge wattage, wear/health %, cycle
  count, capacity, voltage, and estimated time to target — strictly read-only,
  no elevation, no WMI.
- **Native Windows 11 WPF Client (`ChargePilot.App`):** IPC-only tray popup,
  collision-free 0–100 Smart Charge Rail with quick target presets, 6-section
  Settings with live validation preview, Diagnostics with activity timeline,
  compact desktop Widget, Onboarding, and deduplicated Toast notifications.
- **Slim Per-User Installer (`ChargePilot.Setup` + `installer/`):** Shared
  self-contained `win-x64` deployment, native Win32 progress bootstrapper,
  Start Menu AppUserModelID indexing, upgrade preference preservation, pruned
  backups, and verified clean uninstallation.

## Quick Start (Development)

Requirements: Windows 10/11 x64 and [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
# Restore, build, and run all automated tests (zero live hardware writes)
.\scripts\bootstrap.ps1

# Or directly with dotnet CLI
dotnet build .\LenovoChargePilot.sln -c Debug
dotnet test .\LenovoChargePilot.sln -c Debug --no-build
```

Run the Agent and WPF client locally:

```powershell
dotnet run --project .\src\ChargePilot.Engine\ChargePilot.Engine.csproj -c Debug -- --agent
dotnet run --project .\src\ChargePilot.App\ChargePilot.App.csproj -c Debug
```

Preview any UI surface without running an Agent or touching hardware:

```powershell
dotnet run --project .\src\ChargePilot.App\ChargePilot.App.csproj -c Debug -- --preview=rapid --theme=Dark --surface=main
```

## Build & Package Release (`win-x64`)

```powershell
# Build shared self-contained binaries + slim ChargePilot-Setup-0.3.0.exe + ZIP + SHA256SUMS
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\package-release.ps1 -Configuration Release

# Validate install / repair / upgrade / uninstall in 100% isolated temp directories
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\validate-release-install.ps1
```

## Safety Guarantees

- **Guardian Off** is strictly observation-only and performs zero Lenovo writes.
- Automated tests use fakes and never load `PowerBattery.dll` or touch hardware.
- No BIOS/EC/firmware edits, no driver/service modifications, no Vantage UI
  clicking, no registry-cache writes, and no Lenovo binary redistribution.

## Documentation

- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — Solution, engine, IPC, telemetry, and UI architecture
- [docs/DECISIONS.md](docs/DECISIONS.md) — Architecture decision log
- [docs/SETTINGS.md](docs/SETTINGS.md) — Settings model, thresholds, and validation rules
- [docs/DIAGNOSTICS.md](docs/DIAGNOSTICS.md) — Logging, runtime journal, telemetry, and troubleshooting
- [docs/EXIT_BEHAVIOR.md](docs/EXIT_BEHAVIOR.md) — Popup dismiss vs. full Exit ChargePilot contract
- [docs/INSTALLATION.md](docs/INSTALLATION.md) — Per-user setup, upgrades, backups, and uninstallation
- [docs/RELEASE_SIGNING.md](docs/RELEASE_SIGNING.md) — Authenticode signing workflow
- [docs/SAFETY.md](docs/SAFETY.md) — Hardware and OS safety boundaries
