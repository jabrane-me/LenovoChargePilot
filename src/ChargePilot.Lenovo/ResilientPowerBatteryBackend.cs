using ChargePilot.Core;

namespace ChargePilot.Lenovo;

/// <summary>
/// Wraps PowerBatteryBackend discovery so a transient installation failure at
/// startup (for example, while Lenovo Vantage is updating IdeaNotebookAddin)
/// does not leave the Agent permanently stuck in BackendUnavailable.
/// </summary>
public sealed class ResilientPowerBatteryBackend : IChargingModeController, IDisposable
{
    public static readonly TimeSpan DefaultRetryInterval = TimeSpan.FromSeconds(60);

    private readonly Func<IChargingModeController> backendFactory;
    private readonly IClock clock;
    private readonly TimeSpan retryInterval;
    private readonly object syncRoot = new();

    private IChargingModeController? liveBackend;
    private UnavailableChargingModeController unavailableFallback;
    private long lastAttemptTimestamp;
    private bool hasAttempted;
    private bool disposed;

    public ResilientPowerBatteryBackend(
        Func<IChargingModeController>? backendFactory = null,
        IClock? clock = null,
        TimeSpan? retryInterval = null)
    {
        this.backendFactory = backendFactory ?? OpenDefaultBackend;
        this.clock = clock ?? new SystemClock();
        this.retryInterval = retryInterval is { } interval && interval > TimeSpan.Zero
            ? interval
            : DefaultRetryInterval;
        unavailableFallback = new UnavailableChargingModeController(
            "The verified Lenovo PowerBattery backend has not been opened yet.");

        TryAcquireBackend(force: true);
    }

    public string Backend => GetActiveController().Backend;

    public bool IsAvailable() => GetActiveController().IsAvailable();

    public ValueTask<ChargingCapabilities> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default) =>
        GetActiveController().GetCapabilitiesAsync(cancellationToken);

    public ValueTask<ModeReadResult> ReadAsync(
        CancellationToken cancellationToken = default) =>
        GetActiveController().ReadAsync(cancellationToken);

    public ValueTask<ModeSetResult> SetAsync(
        ChargingMode mode,
        ModeWriteOptions options,
        CancellationToken cancellationToken = default) =>
        GetActiveController().SetAsync(mode, options, cancellationToken);

    public ValueTask<ModeVerificationResult> VerifyAsync(
        ChargingMode expectedMode,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        GetActiveController().VerifyAsync(expectedMode, timeout, cancellationToken);

    public void Dispose()
    {
        IDisposable? toDispose;
        lock (syncRoot)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            toDispose = liveBackend as IDisposable;
            liveBackend = null;
        }

        toDispose?.Dispose();
    }

    private IChargingModeController GetActiveController()
    {
        IChargingModeController? current = Volatile.Read(ref liveBackend);
        if (current is not null && current.IsAvailable())
        {
            return current;
        }

        return TryAcquireBackend(force: false);
    }

    private IChargingModeController TryAcquireBackend(bool force)
    {
        lock (syncRoot)
        {
            if (disposed)
            {
                return unavailableFallback;
            }

            if (liveBackend is not null && liveBackend.IsAvailable())
            {
                return liveBackend;
            }

            if (!force
                && hasAttempted
                && clock.GetElapsedTime(lastAttemptTimestamp) < retryInterval)
            {
                return unavailableFallback;
            }

            hasAttempted = true;
            lastAttemptTimestamp = clock.GetTimestamp();

            try
            {
                IChargingModeController candidate = backendFactory();
                if (candidate.IsAvailable())
                {
                    Volatile.Write(ref liveBackend, candidate);
                    return candidate;
                }

                (candidate as IDisposable)?.Dispose();
                unavailableFallback = new UnavailableChargingModeController(
                    "The Lenovo charging-mode backend reported unavailable.");
                return unavailableFallback;
            }
            catch (Exception exception) when (IsExpectedOpenFailure(exception))
            {
                unavailableFallback = new UnavailableChargingModeController(
                    $"The verified Lenovo PowerBattery backend could not be opened: {exception.Message}");
                return unavailableFallback;
            }
        }
    }

    private static IChargingModeController OpenDefaultBackend()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            return new UnavailableChargingModeController(
                "ChargePilot Lenovo control requires a Windows x64 process.");
        }

        return PowerBatteryBackend.OpenInstalled();
    }

    private static bool IsExpectedOpenFailure(Exception exception) => exception is
        FileNotFoundException
        or DirectoryNotFoundException
        or InvalidOperationException
        or InvalidDataException
        or BadImageFormatException
        or PlatformNotSupportedException
        or UnauthorizedAccessException
        or IOException
        or System.ComponentModel.Win32Exception;
}
