# ChargePilot Diagnostics (`v0.3.0`)

ChargePilot separates human-readable operational status from raw technical
evidence so problems are immediately actionable without overwhelming normal use.

## Persistent Diagnostic Files (`%LOCALAPPDATA%\ChargePilot\`)

| File | Purpose |
| --- | --- |
| `logs\engine.jsonl` | Size-rotated structured JSONL event log of every state transition, native mode operation, and fault/warning. |
| `runtime-state.json` | Atomic recovery journal (`schemaVersion: 1`): last verified mode, `protectionReduced`, active session, target hold, telemetry snapshot, `settingsRevision`, process session ID, and heartbeat timestamp. |
| `settings.json` | Validated user policy (`schemaVersion: 2`) with monotonic `settingsRevision`. |
| `ui-preferences.json` | Presentation, theme, widget, and notification preferences (`SchemaVersion: 2`). |
| `install-backups\` | Pruned upgrade backups (up to 5 most recent) of `install-manifest.json`, `settings.json`, and `ui-preferences.json`. |

### Corrupt File Quarantine

- If `runtime-state.json` or `settings.json` is malformed or truncated, the
  Agent quarantines the damaged file with a `.corrupt-<timestamp>-<id>.json`
  suffix (preserving forensic evidence), surfaces a visible warning in IPC
  status (`RuntimeStoreWarning` / `SettingsWarning`), and falls back safely
  (re-establishing a verified Conservation baseline when Guardian is On).
- Atomic writes use bounded retries for transient Windows antivirus/indexer
  file locks without leaving orphaned `.TMP` files behind.

## Structured Event Records (`engine.jsonl`)

- **Transition records:** previous/new state, reason, battery percentage, AC
  and charging state, observed/requested Lenovo mode, settings revision,
  session ID, and UTC timestamp.
- **Mode-operation records:** backend name, requested mode/raw integer, before
  mode/raw integer, direct read-back mode/raw integer, write/accepted/verified
  booleans, native return code, elapsed time, reason, telemetry context, and
  error message.

The Agent also maintains a bounded in-memory ring buffer (`RecentActivity`,
last 25 transitions and mode operations) surfaced directly in the Diagnostics
window timeline.

## Rich Read-Only Hardware Telemetry

In addition to basic Win32 `GetSystemPowerStatus`, `ChargePilot.Telemetry`
collects read-only kernel/battery telemetry (zero writes, zero elevation, zero
WMI, gracefully `null` if unavailable):

- Battery presence detection (`BatteryFlag & 0x80`) and `0–100%` bounds guard
- Live signed charge/discharge rate (`ChargeRateMilliwatts`)
- Remaining, full-charge, and design capacity (`mWh`)
- Computed battery health / wear percentage (`FullCharge / Design * 100`)
- Cycle count, terminal voltage (`mV`), optional temperature (`°C`)
- Estimated runtime remaining and estimated time to target during AC charging

## IPC Status & Troubleshooting Actions

Query live read-only status from the command line:

```powershell
& "$env:LOCALAPPDATA\Programs\ChargePilot\ChargePilot.Engine.exe" --status
```

Exposed status fields include:
- Verified native mode & raw mode (intentionally separate from electrical
  charging state — Conservation read-back is never reported as proof that
  current draw stopped)
- Monotonic-safe heartbeat age & Agent connection health
- Backend availability, resolved `PowerBattery.dll` path, and capability flags
- Cached Task Scheduler startup health (validated via locale-independent XML;
  refreshable on demand via `refresh-startup-health`)
- Modern Standby (`AoAc`) detection and live `sleepInhibitionActive` /
  `sleepInhibitionError` state
- `ChargePlateauDetected`, `HighChargeDangerActive`, and `CanClearFault`
  (paired with the `clear-fault` IPC action to recover from transient mode or
  sleep-inhibition faults without toggling Guardian Off/On)

## Direct Hardware Probe

For read-only inspection of the installed Lenovo `PowerBattery.dll` outside the
Agent:

```powershell
.\scripts\run-probe.ps1 inspect
.\scripts\run-probe.ps1 status
```
