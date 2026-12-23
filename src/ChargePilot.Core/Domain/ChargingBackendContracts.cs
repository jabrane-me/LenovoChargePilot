namespace ChargePilot.Core;

public sealed record ChargingCapabilities(
    bool CanRead,
    bool CanSetNormal,
    bool CanSetConservation,
    bool CanSetRapid,
    string Backend,
    string? Detail = null);

public sealed record ModeReadResult(
    bool Available,
    bool Verified,
    ChargingMode? Mode,
    int? RawMode,
    string Backend,
    string? Error,
    TimeSpan Elapsed,
    DateTimeOffset ObservedAtUtc);

public sealed record ModeWriteOptions(
    TimeSpan SettleDelay,
    TimeSpan VerificationTimeout,
    TimeSpan OperationTimeout)
{
    public static ModeWriteOptions ConservativeDefaults { get; } = new(
        TimeSpan.FromMilliseconds(750),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(5));
}

public sealed record ModeSetResult(
    ChargingMode RequestedMode,
    int RequestedRawMode,
    bool WriteAttempted,
    bool WriteAccepted,
    bool ReadBackVerified,
    ChargingMode? BeforeMode,
    int? BeforeRawMode,
    ChargingMode? ReadBackMode,
    int? ReadBackRawMode,
    int? NativeReturnCode,
    string Backend,
    string? Error,
    TimeSpan Elapsed,
    DateTimeOffset CompletedAtUtc);

public sealed record ModeVerificationResult(
    ChargingMode ExpectedMode,
    bool Verified,
    ChargingMode? ActualMode,
    int? ActualRawMode,
    string Backend,
    string? Error,
    TimeSpan Elapsed,
    DateTimeOffset ObservedAtUtc);

/// <summary>
/// The only mode-control seam used by the Guardian engine. Implementations own
/// the native ABI; the engine owns policy and safety decisions.
/// </summary>
public interface IChargingModeController
{
    string Backend { get; }

    bool IsAvailable();

    ValueTask<ChargingCapabilities> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default);

    ValueTask<ModeReadResult> ReadAsync(
        CancellationToken cancellationToken = default);

    ValueTask<ModeSetResult> SetAsync(
        ChargingMode mode,
        ModeWriteOptions options,
        CancellationToken cancellationToken = default);

    ValueTask<ModeVerificationResult> VerifyAsync(
        ChargingMode expectedMode,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}
