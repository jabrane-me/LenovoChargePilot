namespace ChargePilot.Core;

public static class AgentIpcCommands
{
    public const string Ping = "ping";
    public const string Status = "status";
    public const string GetStatus = "get-status";
    public const string SetGuardian = "set-guardian";
    public const string ApplySettings = "apply-settings";
    public const string SetStartup = "set-startup";
    public const string SleepSafely = "sleep-safely";
    public const string Shutdown = "shutdown";
    public const string ExitApplication = "exit-application";
    public const string ClearFault = "clear-fault";
    public const string RefreshStartupHealth = "refresh-startup-health";
}

public enum StartupRegistrationState
{
    Unknown,
    Enabled,
    Disabled,
    Unhealthy,
}

public sealed record StartupHealth(
    StartupRegistrationState State,
    bool IsHealthy,
    string Detail,
    DateTimeOffset CheckedAtUtc);

public sealed record GuardianActivityEntry(
    DateTimeOffset TimestampUtc,
    string Kind,
    string Summary,
    GuardianState? State = null,
    ChargingMode? ObservedMode = null,
    ChargingMode? RequestedMode = null,
    int? BatteryPercentage = null,
    bool? Succeeded = null);

public sealed record GuardianEngineSnapshot(
    GuardianRuntimeState RuntimeState,
    GuardianSettings Settings,
    BatteryTelemetry? LastTelemetry,
    bool SleepInhibitionActive,
    string? SleepInhibitionError,
    bool ChargePlateauDetected,
    string? ChargePlateauDetail,
    bool HighChargeDangerActive,
    bool CanClearFault,
    IReadOnlyList<GuardianActivityEntry> RecentActivity);

public sealed record AgentStatusSnapshot(
    string ProtocolVersion,
    string AgentProcessSessionIdentifier,
    int SettingsRevision,
    string CurrentSessionIdentifier,
    GuardianState GuardianState,
    bool GuardianEnabled,
    bool ProtectionReduced,
    ChargingMode? RequestedBoostMode,
    ChargingMode? LastVerifiedMode,
    int? LastVerifiedRawMode,
    int? BatteryPercentage,
    AcPowerState AcState,
    BatteryChargingState ChargingState,
    int? TargetPercentage,
    int? SecureTrigger,
    int? ResumeTrigger,
    bool TargetHoldActive,
    int? LastCompletedTarget,
    int? ResumeBelowPercentage,
    int? CompletedAtPercentage,
    DateTimeOffset? CompletedAtUtc,
    string? HoldReason,
    DateTimeOffset? LastSuccessfulConservationRestorationUtc,
    DateTimeOffset HeartbeatTimestampUtc,
    DateTimeOffset UpdatedTimestampUtc,
    bool BackendAvailable,
    string Backend,
    StartupHealth StartupHealth,
    ChargingCapabilities? BackendCapabilities = null,
    string? RuntimeJournalWarning = null,
    GuardianSettings? Settings = null,
    bool SleepInhibitionActive = false,
    string? SleepInhibitionError = null,
    BatteryTelemetry? Telemetry = null,
    string? SettingsWarning = null,
    bool ChargePlateauDetected = false,
    string? ChargePlateauDetail = null,
    bool HighChargeDangerActive = false,
    bool ModernStandbyDetected = false,
    bool CanClearFault = false,
    IReadOnlyList<GuardianActivityEntry>? RecentActivity = null);

public sealed record AgentRequest(
    string Command,
    string? RequestId = null,
    bool? GuardianEnabled = null,
    GuardianSettings? Settings = null,
    bool? StartWithWindows = null);

public sealed record AgentResponse(
    bool Success,
    string? Error,
    string? RequestId,
    AgentStatusSnapshot? Status);

public sealed record AgentHeartbeatStatus(
    bool IsAlive,
    TimeSpan Age,
    DateTimeOffset? HeartbeatTimestampUtc,
    string Detail);

public static class AgentHeartbeatEvaluator
{
    private static readonly TimeSpan NegativeClockSkewTolerance = TimeSpan.FromSeconds(-5);

    public static AgentHeartbeatStatus Evaluate(
        GuardianRuntimeState? runtimeState,
        DateTimeOffset now,
        TimeSpan maximumAge)
    {
        if (runtimeState is null)
        {
            return new(false, TimeSpan.MaxValue, null, "No Agent runtime state has been recorded.");
        }

        TimeSpan age = now - runtimeState.HeartbeatTimestampUtc;
        bool alive = age >= NegativeClockSkewTolerance && age <= maximumAge;
        string detail = alive
            ? age < TimeSpan.Zero
                ? "Agent heartbeat is current (minor negative clock skew tolerated)."
                : "Agent heartbeat is current."
            : age < NegativeClockSkewTolerance
                ? $"Agent heartbeat timestamp is ahead of system clock by {(-age).TotalSeconds:0} seconds."
                : $"Agent heartbeat is stale by {age.TotalSeconds:0} seconds.";
        return new(
            alive,
            age,
            runtimeState.HeartbeatTimestampUtc,
            detail);
    }
}
