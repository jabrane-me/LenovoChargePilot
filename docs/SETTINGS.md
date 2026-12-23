# ChargePilot Settings (`v0.3.0`)

Settings are stored atomically at `%LOCALAPPDATA%\ChargePilot\settings.json`
with `schemaVersion` (currently `2`) and monotonic `settingsRevision`. Invalid
combinations are rejected with an explicit validation message and never
silently rewritten.

## Schema Defaults & Live Compatibility

```text
GuardianEnabled                    false   (safe default on fresh install)
StartWithWindows                   true    (preserved across upgrades!)
PreventSleepWhileBoostCharging     false   (preserved if user enables it)
TargetPercentage                   80      (allowed: 61–99)
BoostStartPercentage               60      (allowed: 0 to SecureTrigger - 1)
StopLeadPercentage                 1       (allowed: 0 to Target - 1)
RechargeHysteresisPercentage       5       (must be > StopLeadPercentage)
RapidBoostEnabled                  false
HighTargetAcknowledged             false   (required true for targets 95–99)
```

> **Live configuration compatibility:** Both `BoostStartPercentage = 0` and
> `StopLeadPercentage = 0` are first-class valid configurations (for example:
> `Target = 85`, `BoostStart = 0`, `StopLead = 0`, `RechargeHysteresis = 5`,
> `RapidBoostEnabled = true`, `PreventSleepWhileBoostCharging = true`,
> `StartWithWindows = false`). Schema migrations preserve all existing user
> values without resetting them.

## Derived Thresholds

```text
SecureTrigger = TargetPercentage - StopLeadPercentage
ResumeTrigger = TargetPercentage - RechargeHysteresisPercentage
```

- **Target ranges & warnings:**
  - `61–85%`: standard posture
  - `86–94%`: high-charge advisory warning
  - `95–99%`: critical high-charge warning requiring explicit
    `HighTargetAcknowledged = true` checkbox confirmation before save
  - `100%`: disallowed (`TargetPercentage < 100`)
- **Ordering invariants:**
  - `0 <= BoostStartPercentage < SecureTrigger <= TargetPercentage`
  - `0 <= StopLeadPercentage`
  - `RechargeHysteresisPercentage > StopLeadPercentage` and `ResumeTrigger < SecureTrigger`
  - All poll intervals, settle delays, verification/write timeouts, and heartbeat intervals must be positive; retry and restart limits are bounded.

## Sleep & Suspend Controls

- **Automatic OS suspend protection (always active when Guardian is On):**
  If Windows suspends (lid close or Start -> Sleep) while `ProtectionReduced`
  is true, the Agent synchronously restores Conservation before suspend
  completes.
- **`PreventSleepWhileBoostCharging`:** Optional convenience setting (schema
  default `false`). While Guardian supervises a verified Normal/Rapid boost on
  AC, the Agent holds a process-scoped `PowerCreateRequest`
  (`PowerRequestSystemRequired`, plus `PowerRequestExecutionRequired` on Modern
  Standby `AoAc`). It suppresses automatic idle sleep only — the display still
  turns off normally, and explicit Sleep, lid close, hibernation, and shutdown
  remain honored.
- **Sleep safely (contextual action):** Available in the popup during an active
  AC boost before the secure trigger. Restores and directly verifies
  Conservation before asking Windows for normal non-critical sleep.

## Advanced Timing & Monitoring Parameters

All 20 advanced parameters are exposed in the **Advanced** section of Settings
(grouped into Polling, Mode Verification & Retries, Safety & Alerts, and
Lifecycle & Supervision):

- **Polling:** `ActivePollIntervalMilliseconds` (15s),
  `IdleAcPollIntervalMilliseconds` (30s), `OnBatteryPollIntervalMilliseconds`
  (60s), `NearTargetPollIntervalMilliseconds` (5s when actively boosting near
  target), `PowerStatusPollIntervalMilliseconds` (1s fallback alongside OS
  power notifications).
- **Mode Verification & Retries:** `ModeSettleDelayMilliseconds` (750ms),
  `ModeVerificationTimeoutMilliseconds` (5s read-back polling budget),
  `ModeWriteTimeoutMilliseconds` (5s), `ConservationRestoreRetryCount` (2),
  `ConservationRestoreRetryDelayMilliseconds` (1s).
- **Safety & Alerts:** `TelemetryUnknownGracePeriodMilliseconds` (15s),
  `ChargePlateauWarningMinutes` (15m), `DangerMarginPercentage` (5%),
  `DangerThresholdPercentage` (90%), `CriticalAlertRepeatSeconds` (300s),
  `NormalAlertRepeatSeconds` (900s).
- **Lifecycle & Supervision:** `StartupInitializationDelayMilliseconds` (1.5s),
  `ShutdownRestoreTimeoutMilliseconds` (5s), `EngineHeartbeatSeconds` (30s),
  `AgentRestartDelaySeconds` (5s), `AgentMaximumRestartAttempts` (3).

## Startup Registration Independence

`StartWithWindows` is persisted independently of `GuardianEnabled` and controls
both per-user Task Scheduler logon tasks (`ChargePilot.Agent.<SID>` and
`ChargePilot.Tray.<SID>`) together. Upgrades honor the saved value in
`settings.json`. If enabled while either task is missing or misconfigured,
Diagnostics and the popup surface a clear, actionable repair prompt.

## UI Preferences (`ui-preferences.json`)

Visual, widget, tray-startup, and per-event notification preferences live in
`%LOCALAPPDATA%\ChargePilot\ui-preferences.json` (`SchemaVersion: 2`, loaded
case-insensitively to preserve existing PascalCase files cleanly).
