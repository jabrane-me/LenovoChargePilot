using ChargePilot.Core;

namespace ChargePilot.Lenovo;

/// <summary>
/// Safe observation/control seam used when the installed Lenovo backend cannot
/// be opened. It never attempts a native write.
/// </summary>
public sealed class UnavailableChargingModeController : IChargingModeController
{
    public UnavailableChargingModeController(string detail)
    {
        Detail = string.IsNullOrWhiteSpace(detail) ? "The Lenovo backend is unavailable." : detail;
    }

    public string Detail { get; }

    public string Backend => "Lenovo PowerBattery.dll / unavailable";

    public bool IsAvailable() => false;

    public ValueTask<ChargingCapabilities> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new ChargingCapabilities(
            false,
            false,
            false,
            false,
            Backend,
            Detail));
    }

    public ValueTask<ModeReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new ModeReadResult(
            false,
            false,
            null,
            null,
            Backend,
            Detail,
            TimeSpan.Zero,
            DateTimeOffset.UtcNow));
    }

    public ValueTask<ModeSetResult> SetAsync(
        ChargingMode mode,
        ModeWriteOptions options,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new ModeSetResult(
            mode,
            (int)mode,
            false,
            false,
            false,
            null,
            null,
            null,
            null,
            null,
            Backend,
            Detail,
            TimeSpan.Zero,
            DateTimeOffset.UtcNow));
    }

    public ValueTask<ModeVerificationResult> VerifyAsync(
        ChargingMode expectedMode,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new ModeVerificationResult(
            expectedMode,
            false,
            null,
            null,
            Backend,
            Detail,
            TimeSpan.Zero,
            DateTimeOffset.UtcNow));
    }
}
