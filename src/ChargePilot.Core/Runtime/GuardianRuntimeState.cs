namespace ChargePilot.Core;

public sealed record GuardianRuntimeState
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public int SettingsRevision { get; init; } = 1;
    public GuardianState State { get; init; } = GuardianState.GuardianOffObserving;
    public bool GuardianEnabled { get; init; }
    public string CurrentSessionIdentifier { get; init; } = string.Empty;
    public bool ProtectionReduced { get; init; }
    public ChargingMode? RequestedBoostMode { get; init; }
    public ChargingMode? LastVerifiedLenovoMode { get; init; }
    public int? LastVerifiedRawMode { get; init; }
    public int? LastBatteryPercentage { get; init; }
    public AcPowerState LastAcState { get; init; } = AcPowerState.Unknown;
    public BatteryChargingState LastChargingState { get; init; } = BatteryChargingState.Unknown;
    public int? ActiveTargetPercentage { get; init; }
    public int? SecureTrigger { get; init; }
    public int? ResumeTrigger { get; init; }
    public bool TargetHoldActive { get; init; }
    public int? LastCompletedTarget { get; init; }
    public int? ResumeBelowPercentage { get; init; }
    public int? CompletedAtPercentage { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; init; }
    public string? HoldReason { get; init; }
    public DateTimeOffset? LastSuccessfulConservationRestorationUtc { get; init; }
    public string EngineProcessSessionIdentifier { get; init; } = string.Empty;
    public DateTimeOffset HeartbeatTimestampUtc { get; init; }
    public DateTimeOffset UpdatedTimestampUtc { get; init; }

    public static GuardianRuntimeState CreateNew(DateTimeOffset now, string processSessionIdentifier) => new()
    {
        CurrentSessionIdentifier = Guid.NewGuid().ToString("N"),
        EngineProcessSessionIdentifier = processSessionIdentifier,
        HeartbeatTimestampUtc = now,
        UpdatedTimestampUtc = now,
    };

    public GuardianRuntimeState Touch(DateTimeOffset now) => this with
    {
        HeartbeatTimestampUtc = now,
        UpdatedTimestampUtc = now,
    };

    public GuardianRuntimeState ClearTargetHold() => this with
    {
        TargetHoldActive = false,
        LastCompletedTarget = null,
        ResumeBelowPercentage = null,
        CompletedAtPercentage = null,
        CompletedAtUtc = null,
        HoldReason = null,
    };

    public GuardianRuntimeState CompleteTargetHold(
        int targetPercentage,
        int resumeBelowPercentage,
        int completedAtPercentage,
        DateTimeOffset completedAtUtc,
        string reason) => this with
        {
            TargetHoldActive = true,
            LastCompletedTarget = targetPercentage,
            ResumeBelowPercentage = resumeBelowPercentage,
            CompletedAtPercentage = completedAtPercentage,
            CompletedAtUtc = completedAtUtc,
            HoldReason = reason,
        };
}
