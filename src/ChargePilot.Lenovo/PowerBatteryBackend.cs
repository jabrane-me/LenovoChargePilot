using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ChargePilot.Core;
using ChargePilot.Lenovo.PowerBattery;

namespace ChargePilot.Lenovo;

/// <summary>
/// Reusable adapter for Lenovo's x64 PowerBattery.dll CChargingMode ABI.
/// </summary>
public sealed class PowerBatteryBackend : ChargePilot.Core.IChargingModeController, IDisposable
{
    private const string BackendName = "Lenovo PowerBattery.dll / CChargingMode";
    private static readonly TimeSpan DefaultVerificationPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromSeconds(5);

    private readonly ChargePilot.Lenovo.PowerBattery.IChargingModeController controller;
    private readonly IDisposable? disposableController;
    private readonly TimeSpan verificationPollInterval;
    private readonly TimeSpan readTimeout;
    private readonly SemaphoreSlim operationGate = new(1, 1);

    private int activeNativeCalls;
    private int disposeRequested;
    private int controllerDisposed;

    private PowerBatteryBackend(string dllPath, PowerBatteryChargingModeController controller)
        : this(dllPath, controller, controller, DefaultVerificationPollInterval, DefaultReadTimeout)
    {
    }

    internal PowerBatteryBackend(
        string dllPath,
        ChargePilot.Lenovo.PowerBattery.IChargingModeController controller,
        IDisposable? disposableController = null,
        TimeSpan? verificationPollInterval = null,
        TimeSpan? readTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dllPath);
        ArgumentNullException.ThrowIfNull(controller);
        DllPath = dllPath;
        this.controller = controller;
        this.disposableController = disposableController ?? controller as IDisposable;
        this.verificationPollInterval = verificationPollInterval is { } poll && poll > TimeSpan.Zero
            ? poll
            : DefaultVerificationPollInterval;
        this.readTimeout = readTimeout is { } timeout && timeout > TimeSpan.Zero
            ? timeout
            : DefaultReadTimeout;
    }

    public string Backend => BackendName;

    public string DllPath { get; }

    public static PowerBatteryBackend OpenInstalled()
    {
        PowerBatteryInspection inspection = PowerBatteryInstallation.LocateSingleInstalledInspection();
        PowerBatteryChargingModeController nativeController =
            PowerBatteryChargingModeController.Open(inspection);
        return new PowerBatteryBackend(inspection.AbsolutePath, nativeController);
    }

    public static PowerBatteryBackend Open(string absoluteDllPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absoluteDllPath);
        string path = Path.GetFullPath(absoluteDllPath);
        PowerBatteryChargingModeController nativeController =
            PowerBatteryChargingModeController.Open(path);
        return new PowerBatteryBackend(path, nativeController);
    }

    public bool IsAvailable() => Volatile.Read(ref disposeRequested) == 0;

    public ValueTask<ChargingCapabilities> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new ChargingCapabilities(
            CanRead: IsAvailable(),
            CanSetNormal: IsAvailable(),
            CanSetConservation: IsAvailable(),
            CanSetRapid: IsAvailable(),
            Backend: Backend,
            Detail: DllPath));
    }

    public async ValueTask<ModeReadResult> ReadAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        Stopwatch stopwatch = Stopwatch.StartNew();
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(readTimeout);

        bool gateAcquired = false;
        try
        {
            await operationGate.WaitAsync(timeoutSource.Token);
            gateAcquired = true;
            ThrowIfDisposed();

            int rawMode = await InvokeNativeWithTimeoutAsync(
                controller.GetRawMode,
                timeoutSource.Token);
            stopwatch.Stop();
            if (!PowerBatteryChargeModes.TryFromRaw(rawMode, out PowerBatteryChargeMode nativeMode))
            {
                return new ModeReadResult(
                    Available: true,
                    Verified: false,
                    Mode: null,
                    RawMode: rawMode,
                    Backend: Backend,
                    Error: $"PowerBattery.dll returned an unknown charging mode: {rawMode}.",
                    Elapsed: stopwatch.Elapsed,
                    ObservedAtUtc: DateTimeOffset.UtcNow);
            }

            ChargingMode mode = ToCoreMode(nativeMode);
            return new ModeReadResult(
                Available: true,
                Verified: true,
                Mode: mode,
                RawMode: rawMode,
                Backend: Backend,
                Error: null,
                Elapsed: stopwatch.Elapsed,
                ObservedAtUtc: DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            return new ModeReadResult(
                Available: false,
                Verified: false,
                Mode: null,
                RawMode: null,
                Backend: Backend,
                Error: $"PowerBattery read exceeded the timeout of {readTimeout.TotalMilliseconds:0} ms.",
                Elapsed: stopwatch.Elapsed,
                ObservedAtUtc: DateTimeOffset.UtcNow);
        }
        catch (Exception exception) when (IsExpectedBackendFailure(exception))
        {
            stopwatch.Stop();
            return new ModeReadResult(
                Available: false,
                Verified: false,
                Mode: null,
                RawMode: null,
                Backend: Backend,
                Error: exception.Message,
                Elapsed: stopwatch.Elapsed,
                ObservedAtUtc: DateTimeOffset.UtcNow);
        }
        finally
        {
            if (gateAcquired)
            {
                operationGate.Release();
            }
        }
    }

    public async ValueTask<ModeSetResult> SetAsync(
        ChargingMode mode,
        ModeWriteOptions options,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(options);
        if (options.OperationTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "OperationTimeout must be positive.");
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(options.OperationTimeout);
        try
        {
            return await SetCoreAsync(mode, options, timeoutSource.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return FailedSetResult(
                mode,
                $"PowerBattery operation exceeded the configured timeout of {options.OperationTimeout.TotalMilliseconds:0} ms.");
        }
        catch (Exception exception) when (IsExpectedBackendFailure(exception))
        {
            return FailedSetResult(mode, exception.Message);
        }
    }

    public async ValueTask<ModeVerificationResult> VerifyAsync(
        ChargingMode expectedMode,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Verification timeout must be positive.");
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            ModeReadResult read = await ReadAsync(timeoutSource.Token);
            bool verified = read.Verified && read.Mode == expectedMode;
            return new ModeVerificationResult(
                ExpectedMode: expectedMode,
                Verified: verified,
                ActualMode: read.Mode,
                ActualRawMode: read.RawMode,
                Backend: Backend,
                Error: verified ? null : $"Expected {expectedMode.DisplayName()} but read {read.Mode?.DisplayName() ?? "unknown"}.",
                Elapsed: read.Elapsed,
                ObservedAtUtc: read.ObservedAtUtc);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ModeVerificationResult(
                ExpectedMode: expectedMode,
                Verified: false,
                ActualMode: null,
                ActualRawMode: null,
                Backend: Backend,
                Error: $"PowerBattery verification exceeded the configured timeout of {timeout.TotalMilliseconds:0} ms.",
                Elapsed: timeout,
                ObservedAtUtc: DateTimeOffset.UtcNow);
        }
        catch (Exception exception) when (IsExpectedBackendFailure(exception))
        {
            return new ModeVerificationResult(
                ExpectedMode: expectedMode,
                Verified: false,
                ActualMode: null,
                ActualRawMode: null,
                Backend: Backend,
                Error: exception.Message,
                Elapsed: TimeSpan.Zero,
                ObservedAtUtc: DateTimeOffset.UtcNow);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposeRequested, 1) != 0)
        {
            return;
        }

        // Wait briefly for any active managed operation to release the gate,
        // and NEVER unload PowerBattery.dll while a native call is still executing;
        // if a native call is in flight, its finally block completes disposal.
        bool acquired = operationGate.Wait(TimeSpan.FromSeconds(2));
        try
        {
            if (Volatile.Read(ref activeNativeCalls) == 0)
            {
                CompleteControllerDispose();
            }
        }
        finally
        {
            if (acquired)
            {
                operationGate.Release();
            }
        }
    }

    private async Task<ModeSetResult> SetCoreAsync(
        ChargingMode mode,
        ModeWriteOptions options,
        CancellationToken cancellationToken)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        bool gateAcquired = false;
        ChargingMode? beforeMode = null;
        int? beforeRaw = null;
        NativeSetterResult? setter = null;
        bool writeAttempted = false;
        ChargingMode? lastReadBackMode = null;
        int? lastReadBackRaw = null;

        try
        {
            await operationGate.WaitAsync(cancellationToken);
            gateAcquired = true;
            ThrowIfDisposed();

            int nativeBeforeRaw = await InvokeNativeWithTimeoutAsync(
                controller.GetRawMode,
                cancellationToken);
            beforeRaw = nativeBeforeRaw;
            if (TryToCoreMode(nativeBeforeRaw, out ChargingMode resolvedBeforeMode))
            {
                beforeMode = resolvedBeforeMode;
            }
            else if (mode.IsProtectionReducing())
            {
                // Protection-reducing writes (Normal/Rapid) require a known pre-write mode.
                // Conservation restores MUST still execute so Guardian can fail closed safely.
                stopwatch.Stop();
                return new ModeSetResult(
                    RequestedMode: mode,
                    RequestedRawMode: (int)mode,
                    WriteAttempted: false,
                    WriteAccepted: false,
                    ReadBackVerified: false,
                    BeforeMode: null,
                    BeforeRawMode: beforeRaw,
                    ReadBackMode: null,
                    ReadBackRawMode: null,
                    NativeReturnCode: null,
                    Backend: Backend,
                    Error: $"PowerBattery.dll returned an unknown pre-write charging mode: {nativeBeforeRaw}.",
                    Elapsed: stopwatch.Elapsed,
                    CompletedAtUtc: DateTimeOffset.UtcNow);
            }

            setter = await InvokeNativeWithTimeoutAsync(
                () => controller.SetRawMode(ToNativeMode(mode)),
                cancellationToken);
            writeAttempted = true;

            if (options.SettleDelay > TimeSpan.Zero)
            {
                await Task.Delay(options.SettleDelay, cancellationToken);
            }

            // Poll direct read-back up to VerificationTimeout without issuing any extra writes.
            long verificationStart = Stopwatch.GetTimestamp();
            TimeSpan verificationWindow = options.VerificationTimeout > options.SettleDelay
                ? options.VerificationTimeout - options.SettleDelay
                : TimeSpan.Zero;

            while (true)
            {
                int readBackRaw = await InvokeNativeWithTimeoutAsync(
                    controller.GetRawMode,
                    cancellationToken);
                lastReadBackRaw = readBackRaw;
                if (TryToCoreMode(readBackRaw, out ChargingMode readBackMode))
                {
                    lastReadBackMode = readBackMode;
                    if (readBackMode == mode)
                    {
                        stopwatch.Stop();
                        return new ModeSetResult(
                            RequestedMode: mode,
                            RequestedRawMode: (int)mode,
                            WriteAttempted: true,
                            WriteAccepted: true,
                            ReadBackVerified: true,
                            BeforeMode: beforeMode,
                            BeforeRawMode: beforeRaw,
                            ReadBackMode: readBackMode,
                            ReadBackRawMode: readBackRaw,
                            NativeReturnCode: setter.NativeReturnCode,
                            Backend: Backend,
                            Error: null,
                            Elapsed: stopwatch.Elapsed,
                            CompletedAtUtc: DateTimeOffset.UtcNow);
                    }
                }
                else
                {
                    lastReadBackMode = null;
                }

                TimeSpan remainingVerification = verificationWindow - Stopwatch.GetElapsedTime(verificationStart);
                if (remainingVerification <= TimeSpan.Zero)
                {
                    break;
                }

                TimeSpan pollDelay = remainingVerification < verificationPollInterval
                    ? remainingVerification
                    : verificationPollInterval;
                await Task.Delay(pollDelay, cancellationToken);
            }

            stopwatch.Stop();
            return new ModeSetResult(
                RequestedMode: mode,
                RequestedRawMode: (int)mode,
                WriteAttempted: true,
                WriteAccepted: true,
                ReadBackVerified: false,
                BeforeMode: beforeMode,
                BeforeRawMode: beforeRaw,
                ReadBackMode: lastReadBackMode,
                ReadBackRawMode: lastReadBackRaw,
                NativeReturnCode: setter.NativeReturnCode,
                Backend: Backend,
                Error: lastReadBackMode is null
                    ? $"PowerBattery.dll returned an unknown read-back charging mode: {lastReadBackRaw}."
                    : $"Direct read-back returned {lastReadBackMode.Value.DisplayName()}.",
                Elapsed: stopwatch.Elapsed,
                CompletedAtUtc: DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (writeAttempted)
        {
            stopwatch.Stop();
            return new ModeSetResult(
                RequestedMode: mode,
                RequestedRawMode: (int)mode,
                WriteAttempted: true,
                WriteAccepted: setter is not null,
                ReadBackVerified: false,
                BeforeMode: beforeMode,
                BeforeRawMode: beforeRaw,
                ReadBackMode: lastReadBackMode,
                ReadBackRawMode: lastReadBackRaw,
                NativeReturnCode: setter?.NativeReturnCode,
                Backend: Backend,
                Error: "PowerBattery operation was cancelled after the native write; direct read-back was not completed.",
                Elapsed: stopwatch.Elapsed,
                CompletedAtUtc: DateTimeOffset.UtcNow);
        }
        finally
        {
            if (gateAcquired)
            {
                operationGate.Release();
            }
        }
    }

    private async Task<T> InvokeNativeWithTimeoutAsync<T>(
        Func<T> nativeCall,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        Interlocked.Increment(ref activeNativeCalls);
        if (Volatile.Read(ref disposeRequested) != 0)
        {
            if (Interlocked.Decrement(ref activeNativeCalls) == 0)
            {
                CompleteControllerDispose();
            }

            throw new ObjectDisposedException(nameof(PowerBatteryBackend));
        }

        Task<T> task = Task.Run(() =>
        {
            try
            {
                return nativeCall();
            }
            finally
            {
                if (Interlocked.Decrement(ref activeNativeCalls) == 0
                    && Volatile.Read(ref disposeRequested) != 0)
                {
                    CompleteControllerDispose();
                }
            }
        });

        return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void CompleteControllerDispose()
    {
        if (Interlocked.Exchange(ref controllerDisposed, 1) == 0)
        {
            disposableController?.Dispose();
        }
    }

    private ModeSetResult FailedSetResult(ChargingMode mode, string error) => new(
        RequestedMode: mode,
        RequestedRawMode: (int)mode,
        WriteAttempted: false,
        WriteAccepted: false,
        ReadBackVerified: false,
        BeforeMode: null,
        BeforeRawMode: null,
        ReadBackMode: null,
        ReadBackRawMode: null,
        NativeReturnCode: null,
        Backend: Backend,
        Error: error,
        Elapsed: TimeSpan.Zero,
        CompletedAtUtc: DateTimeOffset.UtcNow);

    private static bool TryToCoreMode(int rawMode, out ChargingMode mode)
    {
        if (!PowerBatteryChargeModes.TryFromRaw(rawMode, out PowerBatteryChargeMode nativeMode))
        {
            mode = default;
            return false;
        }

        mode = ToCoreMode(nativeMode);
        return true;
    }

    private static int ToNativeMode(ChargingMode mode) => mode switch
    {
        ChargingMode.Normal => (int)PowerBatteryChargeMode.Normal,
        ChargingMode.Conservation => (int)PowerBatteryChargeMode.Conservation,
        ChargingMode.Rapid => (int)PowerBatteryChargeMode.Rapid,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown charging mode."),
    };

    private static ChargingMode ToCoreMode(PowerBatteryChargeMode mode) => mode switch
    {
        PowerBatteryChargeMode.Normal => ChargingMode.Normal,
        PowerBatteryChargeMode.Conservation => ChargingMode.Conservation,
        PowerBatteryChargeMode.Rapid => ChargingMode.Rapid,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown PowerBattery mode."),
    };

    private static bool IsExpectedBackendFailure(Exception exception) => exception is
        InvalidOperationException
        or Win32Exception
        or EntryPointNotFoundException
        or BadImageFormatException
        or PlatformNotSupportedException
        or ObjectDisposedException
        or SEHException;

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposeRequested) != 0, this);
    }
}
