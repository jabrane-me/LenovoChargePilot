namespace ChargePilot.App;

public enum NotificationKind
{
    AppStarted,
    ProtectedAtTarget,
    TargetSecuring,
    StandardBoostStarted,
    RapidBoostStarted,
    RechargeSessionResumed,
    GuardianEnabled,
    AutomaticControlPaused,
    ChargePlanChanged,
    StartupNeedsAttention,
    StartupTaskUnhealthy,
    ModeVerificationFailed,
    ProtectionRestorationFailed,
    BackendUnavailable,
    BatteryTelemetryUnavailable,
    GuardianCannotEnforceTarget,
    ChargerDisconnected,
    ChargerReconnected,
    AgentUnavailable,
    AgentConnected,
    AgentReconnected,
}

public enum NotificationSeverity
{
    Informational,
    Warning,
    Error,
}

public sealed record NotificationContent(
    NotificationKind Kind,
    string Title,
    string Detail,
    NotificationSeverity Severity,
    string? ActionLabel = null,
    string? DeduplicationKey = null);
