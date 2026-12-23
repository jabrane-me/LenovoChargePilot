# Project Context

## Target Machine

- **Model:** Lenovo IdeaPad Gaming 3 15ACH6 (Product family `82K2`)
- **Platform:** AMD Ryzen, Windows 11 x64
- **Native Lenovo Conservation Mode cap:** approximately 55–60%

Never commit machine serial numbers, Windows device IDs, or Windows product IDs
into source control or logs.

## Battery Failure Pattern

When this battery reaches very high charge (especially 100%), the laptop can
abruptly lose battery operation and report `0%` / missing battery — running
only on AC power for weeks before recovering:

- Prior to ChargePilot, a full-charge event caused an ~15-day battery lockout.
- In August 2026, a real-world log trace confirmed that sleeping the laptop
  while Rapid Charge (`2`) was active let the embedded controller charge
  unattended to 100% during sleep, triggering a 21-day `0%` battery lockout
  (Aug 14 -> Sep 4). That incident directly motivated ChargePilot `v0.3.0`'s
  `PBT_APMSUSPEND` OS suspend protection.

## Core Product Workflow

Example with `Target = 85%`, `BoostStart = 0%`, `StopLead = 0%`,
`RechargeHysteresis = 5%`:

1. Guardian is enabled and observes battery telemetry and verified Lenovo mode.
2. On AC below the secure trigger (with no active target hold), the Agent
   journals `protectionReduced = true` and selects `Normal (0)` or `Rapid (2)`.
3. The Agent monitors battery percentage, power state, and OS suspend events
   continuously (tightening polling near target).
4. At the secure trigger (`85%`), or immediately if Windows enters suspend or
   AC disconnects, the Agent switches back to `Conservation (1)` and verifies
   direct read-back equality.
5. A persistent target hold keeps Conservation active until battery drops to or
   below `ResumeTrigger` (`80%`) on AC (or the user raises the target).
6. If any verification fails, ChargePilot surfaces a prominent fault alert and
   instructs the user to verify/unplug manually rather than failing silently.

## Why Direct Control Is Mandatory

Notifications alone cannot protect the battery if ChargePilot cannot reliably
restore and verify Lenovo Conservation Mode (`1`) without UI automation. Direct
control via Lenovo's installed signed x64 `PowerBattery.dll` is the non-negotiable
foundation of the entire application.
