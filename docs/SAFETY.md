# Safety Boundaries (`v0.3.0`)

ChargePilot interacts with charging-mode control on a laptop with documented
high-charge battery lockout behavior. The scope is intentionally narrow and
never justifies broad system modification.

## Permitted Safe Scope

- Read battery percentage, AC/charging status, and read-only Win32/PowrProf/
  SetupAPI hardware battery metrics (`GENERIC_READ`, zero elevation, zero WMI).
- Inspect Lenovo `PowerBattery.dll` already installed by Lenovo Vantage under
  `C:\ProgramData\Lenovo\Vantage\Addins\IdeaNotebookAddin\<ver>\` and verify
  x64 PE architecture, exports, and `O=Lenovo` Authenticode signature.
- Read and set only the confirmed native values (`Normal = 0`,
  `Conservation = 1`, `Rapid = 2`) through the verified `CChargingMode` ABI.
- Journal `protectionReduced = true` atomically before any Normal/Rapid write,
  issue at most one bounded protection-reducing call (zero automatic retries),
  and require direct native read-back equality.
- Intercept OS suspend (`PBT_APMSUSPEND`) while `GuardianEnabled &&
  ProtectionReduced` to synchronously restore Conservation before Windows
  sleeps, preventing EC overshoot to 100% during sleep.
- Hold a temporary process-scoped `PowerCreateRequest` (`SystemRequired`, plus
  `ExecutionRequired` when Modern Standby `AoAc` is detected) ONLY when
  `PreventSleepWhileBoostCharging` is enabled and Guardian owns a verified AC
  boost. Release it immediately when the boost window ends.
- Execute **Sleep safely** during an active AC boost by restoring and directly
  verifying Conservation first, releasing locks, and requesting ordinary
  non-critical Windows sleep (`SetSuspendState(false, false, false)`).
- Record local diagnostics without machine serial numbers or Windows product IDs.
- Manage per-user settings, logs, SID-scoped IPC, Start Menu shortcuts, and
  per-user Task Scheduler startup tasks.

## Strictly Out of Scope (Prohibited)

- BIOS/UEFI, EC, or battery firmware updates or gauge calibration;
- driver installation, replacement, or Lenovo service reconfiguration;
- persistent Windows power-plan, sleep-timeout, hibernate, wake, or boot edits;
- BitLocker, TPM, Secure Boot, or BCD modifications;
- process injection, DLL patching, or trust-list alteration;
- copying or redistributing Lenovo `PowerBattery.dll`;
- raw or guessed ACPI methods, IOCTLs, RPC payloads, or registry control caches;
- Lenovo Vantage, QuickSettingEx, mouse, keyboard, or UI automation;
- forcing critical sleep, hibernate, or shutdown;
- claiming electrical charging stopped or Rapid is faster from mode read-back alone.

## Automated Testing & Live-Machine Policy

- Automated unit, integration, UI preview, and isolated installer tests MUST
  use fakes/temp directories and MUST NEVER load live `PowerBattery.dll`,
  perform hardware writes, or disturb a live installed ChargePilot instance.
- Any supervised live hardware write requires the user's physical presence, a
  known battery percentage below the threshold, one bounded call, and direct
  read-back verification. Stop immediately on any ambiguity.
