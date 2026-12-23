# Exit ChargePilot Behavior (`v0.3.0`)

ChargePilot distinguishes cleanly between hiding the popup window and fully
exiting the application.

## Hiding the Popup (Normal Dismissal)

- Clicking outside the popup, pressing `Esc`, clicking the header close `×`,
  or left-clicking the tray icon again **hides the popup only**.
- The background Agent (`ChargePilot.Engine`), supervisor, and tray icon keep
  running uninterrupted.

## Full Exit (`Exit ChargePilot`)

Choosing **Exit ChargePilot** from the tray menu performs a safety-first full
shutdown of the tray client, Agent worker, and supervisor:

1. **Conservation verification (including when Guardian is Off):**
   - The WPF client sends `exit-application` over per-user IPC.
   - The Agent reads the native Lenovo charging mode and restores + directly
     verifies Conservation (`1`) if it is not already verified.
   - This explicit user-requested exit action applies even when Guardian is
     paused (`GuardianEnabled = false`), without mutating the saved Guardian
     setting.
2. **Exit latch & clean teardown:**
   - Once Conservation is directly verified, the Agent latches `exitPrepared`
     (blocking further boost ticks, `apply-settings`, and `sleep-safely`),
     persists the intentional-shutdown marker, acknowledges the IPC request,
     and stops.
   - The supervisor consumes the intentional-shutdown marker and exits cleanly
     without restarting the Agent.
   - The WPF tray client closes after receiving the acknowledgment.
3. **Failure handling:**
   - **Reachable Agent, Conservation verification fails:** The tray client
     stays open, surfaces the verification failure clearly, and allows retry or
     opening Diagnostics so the battery is never silently left unprotected.
   - **Unreachable / already-stopped Agent:** After a short bounded connect
     timeout (~2.5s), the client shows a clear dialog offering **Exit
     ChargePilot anyway** vs. **Keep open** — never hanging or trapping the
     user.

## Reopening After Full Exit

Launching `ChargePilot.App.exe` again (from the Start Menu or shortcut)
automatically starts the background supervisor (`--supervise` preserving the
configured `--data-root`), waits briefly for Agent readiness, and resumes with
all saved Guardian settings and target-hold state intact. Windows startup
preferences remain unchanged.
