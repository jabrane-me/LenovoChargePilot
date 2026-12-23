# Architecture Decision Log

## D-001 — Direct Control Before UI
**Status:** Accepted  
No UI or automation work relies on unverified control; direct read/write and
read-back verification of `Normal (0)`, `Conservation (1)`, and `Rapid (2)` are
mandatory prerequisites.

## D-002 — Zero UI Automation
**Status:** Accepted  
Lenovo Vantage may be inspected manually for human correlation, but ChargePilot
never automates Vantage windows, clicks, keyboard input, or registry caches.

## D-003 — .NET 8 WPF + Generic Host Architecture
**Status:** Accepted  
C# `.NET 8` x64 WPF (`ChargePilot.App`) paired with a separate
`Microsoft.Extensions.Hosting` `WinExe` background Agent (`ChargePilot.Engine`)
provides low idle footprint, native Win32 integration, and clean separation
between presentation and safety authority.

## D-004 — Architecture-Matched Native Control
**Status:** Superseded by Direct x64 `PowerBattery.dll`  
Early investigation considered an x86 bridge because `PluginsContract.dll` was
x86 (and rejected non-Lenovo callers with `403`). Subsequent binary analysis
proved Lenovo's installed `PowerBattery.dll` is signed x64 native C++ and can
be invoked directly in-process from `.NET 8` x64 (`ChargePilot.Lenovo`). Legacy
x86 stub projects were retired in `v0.3.0`.

## D-005 — Lenovo-Owned API vs. Guessed Low-Level Calls
**Status:** Accepted  
Calling Lenovo's confirmed, signed `PowerBattery.dll` (`CChargingMode`) is
permitted; inventing raw ACPI methods, driver IOCTLs, or firmware commands is
strictly forbidden.

## D-006 — Strict IPC-Only WPF Client Boundary
**Status:** Accepted  
`ChargePilot.App` references ONLY `ChargePilot.Client` and `ChargePilot.Core`.
It never loads `PowerBattery.dll`, writes Lenovo modes, or duplicates Guardian
state-machine logic. Communication uses SID-scoped per-user named pipes with
`PipeOptions.CurrentUserOnly`.

## D-007 — OS Suspend Protection (`PBT_APMSUSPEND`)
**Status:** Accepted (`v0.3.0`)  
Real-world logs showed sleeping during an active Rapid boost causes EC charging
to 100% and a prolonged battery lockout. The Agent therefore intercepts
`PBT_APMSUSPEND` via `PowerRegisterSuspendResumeNotification` and synchronously
restores Conservation before suspend completes.

## D-008 — Shared Self-Contained Runtime & Trimmed Win32 Setup
**Status:** Accepted (`v0.3.0`)  
Publishing `ChargePilot.App` and `ChargePilot.Engine` into a single shared
self-contained `win-x64` directory and replacing WinForms in `ChargePilot.Setup`
with trimmed native Win32 dialogs/progress removes two redundant copies of the
`.NET 8` runtime (~68 MB Setup overhead reduced to ~10 MB) while staying
zero-prerequisite for end users.

## D-009 — Signed-Payload Repackaging Pipeline
**Status:** Accepted (`v0.3.0`)  
Authenticode signing must sign `ChargePilot.App.exe`, `ChargePilot.Engine.exe`,
and `ChargePilot.*.dll` **before** embedding them into
`ChargePilot-Setup-<version>.exe`, then sign the outer setup executable itself
and output to `artifacts\releases\<version>\signed\` without mutating
`unsigned\`.

## D-010 — Per-User Start Menu AUMID & Safe Uninstall Contract
**Status:** Accepted (`v0.3.0`)  
The per-user Start Menu shortcut is stamped with `System.AppUserModel.ID`
(`JabraneMerizak.ChargePilot`) + `SHChangeNotify` so Windows Search indexes it
without requiring `ProgramData`. Interactive uninstall removes all owned data
after one explicit confirmation (`-PreserveUserData` opts out), while
`QuietUninstallString` passes `-SkipConfirmation -PreserveUserData` so silent
automation never destroys user data unexpectedly.
