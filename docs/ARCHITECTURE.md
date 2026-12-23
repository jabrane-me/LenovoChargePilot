# ChargePilot Architecture (`v0.3.0`)

ChargePilot is a two-process Windows 11 x64 utility built on `.NET 8`: a silent
per-user background **Agent** (`ChargePilot.Engine`) that owns all policy and
native hardware control, and a lightweight **WPF tray client**
(`ChargePilot.App`) that communicates exclusively over local named-pipe IPC.

## Process & Project Topology

```text
ChargePilot.Engine (net8.0-windows, x64 WinExe — background authority)
  ├── GuardianEngine (ChargePilot.Core state machine & policy)
  ├── ResilientPowerBatteryBackend (ChargePilot.Lenovo -> installed signed PowerBattery.dll)
  ├── WindowsBatteryTelemetrySource (ChargePilot.Telemetry -> read-only Win32/PowrProf/SetupAPI)
  ├── OS Suspend/Resume & AC Power Notifications (PBT_APMSUSPEND / PBT_APMRESUMEAUTOMATIC)
  ├── WindowsSystemSleepInhibitor (PowerCreateRequest SystemRequired / ExecutionRequired on AoAc)
  ├── Atomic JSON stores (settings.json, runtime-state.json) + size-rotated engine.jsonl
  ├── SingleInstanceGuard (per-user Local\ mutex) + AgentSupervisor (bounded restart)
  ├── TaskSchedulerStartupRegistration (locale-independent XML validation, cached health)
  └── AgentIpcServer (concurrent per-user named pipe, PipeOptions.CurrentUserOnly)

ChargePilot.Client (net8.0-windows — thin IPC client library)
  └── ChargePilotAgentClient + PipeNameProvider (cached current-user SID)

ChargePilot.App (net8.0-windows, x64 WPF WinExe — presentation only)
  ├── Tray icon, taskbar-anchored popup, SmartChargeRail + quick target presets
  ├── 6-section Settings (live validation + rail preview), Diagnostics (activity timeline)
  ├── Compact desktop Widget, Onboarding, non-activating Toast stack
  └── References ONLY ChargePilot.Client and ChargePilot.Core (zero hardware access)

ChargePilot.Probe (net8.0-windows, x64 Console Exe — direct diagnostic harness)
  └── References ChargePilot.Lenovo for read-only inspect/status and supervised writes

ChargePilot.Setup (net8.0-windows, x64 trimmed WinExe — per-user installer bootstrapper)
  └── Native Win32 progress window, single-instance mutex, CLI flags, embedded Payload.zip
```

## Project Responsibilities

| Project | TFM | Ownership |
| --- | --- | --- |
| `ChargePilot.Core` | `net8.0` | Pure domain models, validated `GuardianSettings`, explicit `GuardianEngine` state machine, target hold & hysteresis, monotonic `IClock`, IPC contracts/constants, `GuardianActivityEntry`. Zero WPF or Win32 dependencies. |
| `ChargePilot.Lenovo` | `net8.0-windows` | Native x64 `PowerBattery.dll` discovery, PE/export/Authenticode verification (`O=Lenovo`), pinned 16-byte `CChargingMode` interop, `PowerBatteryBackend`, and `ResilientPowerBatteryBackend` backoff recovery. Knows nothing about targets, UI, or startup. |
| `ChargePilot.Telemetry` | `net8.0-windows` | Strictly read-only battery/AC telemetry: `GetSystemPowerStatus` (handling `0x80` battery-absent and `>100%` guards), `CallNtPowerInformation(SystemBatteryState)`, and read-only `SetupAPI`/`IOCTL_BATTERY_QUERY_*` (wattage, mWh, health/wear %, cycle count, voltage, optional temp). |
| `ChargePilot.Client` | `net8.0-windows` | Per-user `PipeNameProvider` and `ChargePilotAgentClient` with bounded deadlines and `PipeOptions.CurrentUserOnly`. |
| `ChargePilot.Engine` | `net8.0-windows` | `Microsoft.Extensions.Hosting` worker (`WinExe`), single-instance guard, supervisor, atomic persistence with AV-lock retries & corrupt quarantine, JSONL event log, cached XML Task Scheduler health, OS power/suspend notifications, and concurrent named-pipe IPC server. |
| `ChargePilot.App` | `net8.0-windows` | IPC-only WPF desktop shell (`PerMonitorV2`, Win11 DWM chrome, live system theme tracking). |
| `ChargePilot.Probe` | `net8.0-windows` | Standalone diagnostic CLI referencing `ChargePilot.Lenovo` (`inspect`, `status`, gated live `set`). |
| `ChargePilot.Setup` | `net8.0-windows` | Trimmed native-Win32 setup bootstrapper (~10 MB overhead before payload) wrapping `installer\Install-ChargePilot.ps1`. |

## Native Backend Semantics (`PowerBattery.dll`)

```text
Normal       = 0   (Conservation off, Rapid off)
Conservation = 1   (Protected resting mode)
Rapid        = 2   (Rapid Charge — mutually exclusive with Conservation & Normal)
```

- `PowerBattery.dll` is resolved dynamically under
  `C:\ProgramData\Lenovo\Vantage\Addins\IdeaNotebookAddin\<ver>\` by choosing
  the uniquely highest compatible numeric `FileVersion`. It is never copied or
  redistributed.
- Every protection-reducing write (`Normal` or `Rapid`) atomically persists
  `protectionReduced = true` first, issues **at most one** native write (never
  auto-retried), waits `ModeSettleDelayMilliseconds`, and polls direct
  read-back equality up to `ModeVerificationTimeoutMilliseconds`.
- Conservation restoration is fail-closed (proceeds even if pre-write mode is
  unknown) and uses only the configured bounded retry count.

## Guardian Engine & Safety Lifecycle

1. **Guardian Off (`GuardianEnabled = false`):** Strictly observation-only
   (zero Lenovo writes). Reports `"Automatic control paused"` and warns when
   `Normal` or `Rapid` remains active.
2. **Guardian On (`GuardianEnabled = true`):**
   - On startup, establishes a directly verified Conservation baseline and
     recovers any stale `protectionReduced = true` before evaluating boost
     eligibility.
   - Begins a boost (`Normal` or `Rapid`) on AC when `battery >= BoostStart`,
     `battery < SecureTrigger`, and no active target hold blocks charging.
   - Polls at `NearTargetPollIntervalMilliseconds` (5s default) when actively
     boosting near `SecureTrigger`, `ActivePollIntervalMilliseconds` (15s)
     during general boost, `IdleAcPollIntervalMilliseconds` (30s) when settled
     on AC, and `OnBatteryPollIntervalMilliseconds` (60s) on battery.
   - At `SecureTrigger = Target - StopLead`, verifies Conservation and persists
     a target hold (`ResumeTrigger = Target - RechargeHysteresis`) that
     survives AC reconnect, sleep/resume, and Agent/UI/Windows restarts.
   - Evaluates optional `ChargePlateauWarningMinutes`, `DangerThresholdPercentage`,
     and `TelemetryUnknownGracePeriodMilliseconds`.
3. **OS Suspend Protection (`PBT_APMSUSPEND`):**
   - If Windows enters sleep/lid-close while `GuardianEnabled && ProtectionReduced`,
     `GuardianEngine.PrepareSuspendAsync` synchronously restores Conservation
     within a fast bounded window so the embedded controller cannot charge to
     100% unattended while asleep. On resume (`PBT_APMRESUMEAUTOMATIC`), an
     immediate reconciliation tick runs.
4. **Sleep Safely & Idle-Sleep Inhibition:**
   - **Sleep safely:** Verifies Conservation, releases engine/IPC locks, and
     requests ordinary non-critical Windows sleep (`SetSuspendState(false, false, false)`).
   - **Prevent automatic sleep during boost:** Holds a handle-backed
     `PowerCreateRequest` (`SystemRequired`, plus `ExecutionRequired` on Modern
     Standby `AoAc`) solely during active AC boost.
5. **Recoverable Fault Clearing (`clear-fault`):**
   - Users can trigger `ClearFaultAsync` over IPC from Diagnostics/Popup to
     clear `ModeVerificationFailed`, `ProtectionRestoreFailed`, or
     `SleepInhibitionFailed` and run a fresh verification tick without toggling
     Guardian Off/On.

## IPC Protocol (`AgentIpc`)

- **Transport:** Current-user SID-derived named pipe (`PipeOptions.CurrentUserOnly`),
  concurrent server instances, bounded frame size, per-request read/write
  timeouts, line-delimited UTF-8 JSON.
- **Commands:** `status`, `ping`, `set-guardian`, `apply-settings`,
  `set-startup`, `sleep-safely`, `exit-application`, `shutdown`, `clear-fault`,
  `refresh-startup-health`.
- **Readiness Gate:** IPC begins serving only after engine startup recovery
  completes. Startup task health is cached (refreshed periodically or on
  `set-startup` / `refresh-startup-health`) rather than spawning `schtasks.exe`
  on every UI poll.

## Packaging & Deployment

- **Layout:** Shared self-contained `win-x64` directory (`ChargePilot.App.exe`
  and `ChargePilot.Engine.exe` share a single `.NET 8` WindowsDesktop runtime).
- **Per-User Install:** `%LOCALAPPDATA%\Programs\ChargePilot\` (binaries),
  `%LOCALAPPDATA%\ChargePilot\` (settings, runtime state, logs, pruned backups),
  `%APPDATA%\Microsoft\Windows\Start Menu\Programs\ChargePilot\` (with
  `System.AppUserModel.ID` = `JabraneMerizak.ChargePilot`), and per-user
  Task Scheduler logon tasks (honoring `startWithWindows` across upgrades).
