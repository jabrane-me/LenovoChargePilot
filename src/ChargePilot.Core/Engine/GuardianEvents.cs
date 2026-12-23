namespace ChargePilot.Core;

public sealed record GuardianTransition(
    GuardianState PreviousState,
    GuardianState NewState,
    string Reason,
    int? BatteryPercentage,
    AcPowerState AcState,
    BatteryChargingState ChargingState,
    ChargingMode? ObservedLenovoMode,
    ChargingMode? RequestedLenovoMode,
    int SettingsRevision,
    string SessionIdentifier,
    DateTimeOffset TimestampUtc);

public sealed record ModeOperationRecord(
    string Reason,
    string Backend,
    ChargingMode RequestedMode,
    int RequestedRawMode,
    ChargingMode? BeforeMode,
    int? BeforeRawMode,
    ChargingMode? ReadBackMode,
    int? ReadBackRawMode,
    bool WriteAttempted,
    bool WriteAccepted,
    bool ReadBackVerified,
    int? NativeReturnCode,
    int? BatteryPercentage,
    AcPowerState AcState,
    BatteryChargingState ChargingState,
    TimeSpan Elapsed,
    DateTimeOffset TimestampUtc,
    string? Error);

public sealed record GuardianTickResult(
    GuardianRuntimeState RuntimeState,
    IReadOnlyList<GuardianTransition> Transitions,
    IReadOnlyList<ModeOperationRecord> ModeOperations,
    string Summary);
