using ChargePilot.Core;

namespace ChargePilot.Core.Tests;

internal sealed class FakeChargingModeController : IChargingModeController
{
    private ChargingMode currentMode;

    public FakeChargingModeController(ChargingMode initialMode)
    {
        currentMode = initialMode;
    }

    public string Backend => "fake-charging-mode-backend";

    public bool Available { get; set; } = true;

    public bool CanRead { get; set; } = true;

    public bool CanSetNormal { get; set; } = true;

    public bool CanSetConservation { get; set; } = true;

    public bool CanSetRapid { get; set; } = true;

    public bool ForceUnverifiedModeRead { get; set; }

    public bool ForceReadBackMismatch { get; set; }

    public int WriteCount { get; private set; }

    public List<ChargingMode> RequestedModes { get; } = [];

    public ChargingMode CurrentMode => currentMode;

    public bool IsAvailable() => Available;

    public ValueTask<ChargingCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new ChargingCapabilities(
            CanRead: Available && CanRead,
            CanSetNormal: Available && CanSetNormal,
            CanSetConservation: Available && CanSetConservation,
            CanSetRapid: Available && CanSetRapid,
            Backend,
            "fake capability configuration"));

    public ValueTask<ModeReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new ModeReadResult(
            Available && CanRead,
            Available && CanRead && !ForceUnverifiedModeRead,
            Available && CanRead ? currentMode : null,
            Available && CanRead ? (int)currentMode : null,
            Backend,
            Available ? null : "fake backend unavailable",
            TimeSpan.Zero,
            DateTimeOffset.UtcNow));
    }

    public ValueTask<ModeSetResult> SetAsync(
        ChargingMode mode,
        ModeWriteOptions options,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WriteCount++;
        RequestedModes.Add(mode);
        ChargingMode before = currentMode;
        if (!ForceReadBackMismatch)
        {
            currentMode = mode;
        }

        return ValueTask.FromResult(new ModeSetResult(
            RequestedMode: mode,
            RequestedRawMode: (int)mode,
            WriteAttempted: Available,
            WriteAccepted: Available,
            ReadBackVerified: Available && !ForceReadBackMismatch && currentMode == mode,
            BeforeMode: before,
            BeforeRawMode: (int)before,
            ReadBackMode: Available ? currentMode : null,
            ReadBackRawMode: Available ? (int)currentMode : null,
            NativeReturnCode: Available ? 1 : null,
            Backend: Backend,
            Error: ForceReadBackMismatch ? "fake read-back mismatch" : null,
            Elapsed: TimeSpan.Zero,
            CompletedAtUtc: DateTimeOffset.UtcNow));
    }

    public async ValueTask<ModeVerificationResult> VerifyAsync(
        ChargingMode expectedMode,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ModeReadResult read = await ReadAsync(cancellationToken);
        bool verified = read.Verified && read.Mode == expectedMode;
        return new ModeVerificationResult(
            expectedMode,
            verified,
            read.Mode,
            read.RawMode,
            Backend,
            verified ? null : "fake verification mismatch",
            TimeSpan.Zero,
            DateTimeOffset.UtcNow);
    }
}

internal sealed class FakeBatteryTelemetrySource : IBatteryTelemetrySource
{
    public FakeBatteryTelemetrySource(BatteryTelemetry current)
    {
        Current = current;
    }

    public BatteryTelemetry Current { get; set; }

    public ValueTask<BatteryTelemetry> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Current);
    }
}

internal sealed class FakeRuntimeStore : IGuardianRuntimeStore
{
    public GuardianRuntimeState? Current { get; private set; }

    public int SaveCount { get; private set; }

    public ValueTask<GuardianRuntimeState?> LoadAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Current);

    public ValueTask SaveAsync(GuardianRuntimeState state, CancellationToken cancellationToken = default)
    {
        Current = state;
        SaveCount++;
        return ValueTask.CompletedTask;
    }
}

internal sealed class TestClock : IClock
{
    private long monotonicTicks;

    public DateTimeOffset UtcNow { get; private set; } = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    public List<TimeSpan> Delays { get; } = [];

    public long GetTimestamp() => monotonicTicks;

    public TimeSpan GetElapsedTime(long startingTimestamp) =>
        TimeSpan.FromTicks(Math.Max(0L, monotonicTicks - startingTimestamp));

    public void Advance(TimeSpan delta)
    {
        UtcNow += delta;
        if (delta > TimeSpan.Zero)
        {
            monotonicTicks += delta.Ticks;
        }
    }

    public void StepWallClockOnly(TimeSpan delta)
    {
        UtcNow += delta;
    }

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Delays.Add(delay);
        Advance(delay);
        return Task.CompletedTask;
    }
}

internal sealed class RecordingEventSink : IGuardianEventSink
{
    public List<GuardianTransition> Transitions { get; } = [];

    public List<ModeOperationRecord> ModeOperations { get; } = [];

    public ValueTask OnTransitionAsync(
        GuardianTransition transition,
        CancellationToken cancellationToken = default)
    {
        Transitions.Add(transition);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnModeOperationAsync(
        ModeOperationRecord operation,
        CancellationToken cancellationToken = default)
    {
        ModeOperations.Add(operation);
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeSystemSleepInhibitor : ISystemSleepInhibitor
{
    public string Backend => "fake-system-sleep-inhibitor";

    public bool IsActive { get; private set; }

    public string? LastError { get; private set; }

    public bool FailActivation { get; set; }

    public int ActivationCount { get; private set; }

    public int ReleaseCount { get; private set; }

    public List<bool> Requests { get; } = [];

    public ValueTask<SleepInhibitionResult> SetActiveAsync(
        bool active,
        string reason,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Add(active);
        if (active && FailActivation)
        {
            LastError = "fake activation failure";
            return ValueTask.FromResult(new SleepInhibitionResult(
                false,
                IsActive,
                Backend,
                LastError));
        }

        if (active && !IsActive)
        {
            LastError = null;
            ActivationCount++;
        }
        else if (!active && IsActive)
        {
            LastError = null;
            ReleaseCount++;
        }

        IsActive = active;
        return ValueTask.FromResult(new SleepInhibitionResult(true, active, Backend));
    }

    public ValueTask DisposeAsync()
    {
        if (IsActive)
        {
            ReleaseCount++;
            IsActive = false;
        }

        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeSystemSleepController : ISystemSleepController
{
    public string Backend => "fake-system-sleep-controller";

    public bool AcceptRequest { get; set; } = true;

    public int RequestCount { get; private set; }

    public ValueTask<bool> RequestSleepAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequestCount++;
        return ValueTask.FromResult(AcceptRequest);
    }
}

internal static class GuardianTestData
{
    public static GuardianSettings Settings(
        bool enabled = true,
        bool rapid = false,
        bool preventSleep = false) => GuardianSettings.Defaults with
        {
            GuardianEnabled = enabled,
            RapidBoostEnabled = rapid,
            PreventSleepWhileBoostCharging = preventSleep,
            StartupInitializationDelayMilliseconds = 1,
            ModeSettleDelayMilliseconds = 1,
            ModeVerificationTimeoutMilliseconds = 100,
            ModeWriteTimeoutMilliseconds = 100,
            ConservationRestoreRetryDelayMilliseconds = 1,
            ActivePollIntervalMilliseconds = 1,
            IdleAcPollIntervalMilliseconds = 1,
            OnBatteryPollIntervalMilliseconds = 1,
            NearTargetPollIntervalMilliseconds = 1,
        };

    public static BatteryTelemetry Ac(int percentage) => new(
        percentage,
        AcPowerState.Connected,
        BatteryChargingState.Charging,
        DateTimeOffset.UtcNow,
        "fake");
}
