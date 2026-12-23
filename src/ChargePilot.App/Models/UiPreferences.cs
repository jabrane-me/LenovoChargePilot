namespace ChargePilot.App;

public enum ThemeMode
{
    System,
    Light,
    Dark,
}

public sealed record UiPreferences(
    ThemeMode Theme = ThemeMode.System,
    bool WidgetVisible = false,
    bool OnboardingCompleted = false,
    bool ReduceMotion = false,
    bool WidgetPinned = false,
    double? WidgetLeft = null,
    double? WidgetTop = null,
    bool SilentStartup = true,
    bool NotificationsEnabled = true,
    bool AppStartedNotification = false,
    bool AgentConnectedNotification = false,
    bool AgentDisconnectedNotification = true,
    bool AgentReconnectedNotification = false,
    bool StartupRepairRequiredNotification = true,
    bool StandardBoostStartedNotification = true,
    bool RapidBoostStartedNotification = true,
    bool SecureTriggerReachedNotification = false,
    bool TargetSecuredNotification = true,
    bool RechargeSessionResumedNotification = true,
    bool AcDisconnectedDuringSessionNotification = false,
    bool AcReconnectedDuringSessionNotification = false,
    bool GuardianEnabledNotification = false,
    bool AutomaticControlPausedNotification = true,
    bool ChargePlanChangedNotification = false,
    bool ModeVerificationFailedNotification = true,
    bool ConservationRestorationFailedNotification = true,
    bool BackendUnavailableNotification = true,
    bool BatteryTelemetryUnavailableNotification = true,
    bool StartupTaskUnhealthyNotification = true,
    bool GuardianCannotEnforceTargetNotification = true);

public sealed record UiPreferencesFile(int SchemaVersion, UiPreferences Preferences)
{
    public const int CurrentSchemaVersion = 2;
}
