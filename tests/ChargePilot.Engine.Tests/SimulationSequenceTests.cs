using ChargePilot.Core;

namespace ChargePilot.Engine.Tests;

public sealed class SimulationSequenceTests
{
    [Fact]
    public async Task StandardSessionCompletesHoldThenResumesBelowHysteresis()
    {
        var backend = new SimulatedBackend(ChargingMode.Conservation);
        var telemetry = new SimulatedTelemetry(60);
        using var engine = new SimulationEngine(backend, telemetry, rapid: false);

        await engine.InitializeAsync();
        telemetry.Percentage = 61;
        GuardianTickResult boosted = await engine.TickAsync();
        telemetry.Percentage = 79;
        GuardianTickResult held = await engine.TickAsync();
        telemetry.Percentage = 74;
        GuardianTickResult resumed = await engine.TickAsync();

        Assert.Equal(ChargingMode.Normal, boosted.RuntimeState.LastVerifiedLenovoMode);
        Assert.True(held.RuntimeState.TargetHoldActive);
        Assert.Equal(ChargingMode.Normal, resumed.RuntimeState.LastVerifiedLenovoMode);
        Assert.Equal(
            [ChargingMode.Normal, ChargingMode.Conservation, ChargingMode.Normal],
            backend.RequestedModes);
    }

    [Fact]
    public async Task RapidSessionCompletesConservationTransition()
    {
        var backend = new SimulatedBackend(ChargingMode.Conservation);
        var telemetry = new SimulatedTelemetry(61);
        using var engine = new SimulationEngine(backend, telemetry, rapid: true);

        await engine.InitializeAsync();
        telemetry.Percentage = 79;
        GuardianTickResult secured = await engine.TickAsync();

        Assert.Equal([ChargingMode.Rapid, ChargingMode.Conservation], backend.RequestedModes);
        Assert.Equal(ChargingMode.Conservation, secured.RuntimeState.LastVerifiedLenovoMode);
    }

    [Fact]
    public async Task GuardianOffDuringRapidLeavesRapidUnchangedWithWarning()
    {
        var backend = new SimulatedBackend(ChargingMode.Conservation);
        var telemetry = new SimulatedTelemetry(61);
        using var engine = new SimulationEngine(backend, telemetry, rapid: true);
        await engine.InitializeAsync();
        int writes = backend.WriteCount;

        GuardianTickResult disabled = await engine.SetGuardianEnabledAsync(false);

        Assert.Equal(ChargingMode.Rapid, backend.CurrentMode);
        Assert.Equal(writes, backend.WriteCount);
        Assert.Contains("will not stop charging", disabled.Summary, StringComparison.Ordinal);
    }

    private sealed class SimulationEngine : IDisposable
    {
        private readonly SimulatedBackend backend;
        private readonly SimulatedTelemetry telemetry;
        private readonly GuardianEngine engine;

        public SimulationEngine(SimulatedBackend backend, SimulatedTelemetry telemetry, bool rapid)
        {
            this.backend = backend;
            this.telemetry = telemetry;
            GuardianSettings settings = GuardianSettings.Defaults with
            {
                GuardianEnabled = true,
                RapidBoostEnabled = rapid,
                PreventSleepWhileBoostCharging = false,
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
            engine = new GuardianEngine(settings, backend, telemetry, new MemoryStore(), new InstantClock());
        }

        public Task<GuardianTickResult> InitializeAsync() => engine.InitializeAsync();

        public Task<GuardianTickResult> TickAsync() => engine.TickAsync("accelerated simulation");

        public Task<GuardianTickResult> SetGuardianEnabledAsync(bool enabled) => engine.SetGuardianEnabledAsync(enabled);

        public void Dispose() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed class SimulatedBackend : IChargingModeController
    {
        public SimulatedBackend(ChargingMode initialMode)
        {
            CurrentMode = initialMode;
        }

        public string Backend => "accelerated-simulation-backend";

        public ChargingMode CurrentMode { get; private set; }

        public int WriteCount { get; private set; }

        public List<ChargingMode> RequestedModes { get; } = [];

        public bool IsAvailable() => true;

        public ValueTask<ChargingCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ChargingCapabilities(true, true, true, true, Backend));

        public ValueTask<ModeReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ModeReadResult(true, true, CurrentMode, (int)CurrentMode, Backend, null, TimeSpan.Zero, DateTimeOffset.UtcNow));

        public ValueTask<ModeSetResult> SetAsync(ChargingMode mode, ModeWriteOptions options, CancellationToken cancellationToken = default)
        {
            WriteCount++;
            RequestedModes.Add(mode);
            ChargingMode before = CurrentMode;
            CurrentMode = mode;
            return ValueTask.FromResult(new ModeSetResult(mode, (int)mode, true, true, true, before, (int)before, mode, (int)mode, 1, Backend, null, TimeSpan.Zero, DateTimeOffset.UtcNow));
        }

        public async ValueTask<ModeVerificationResult> VerifyAsync(ChargingMode expectedMode, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            ModeReadResult read = await ReadAsync(cancellationToken);
            return new ModeVerificationResult(expectedMode, read.Mode == expectedMode, read.Mode, read.RawMode, Backend, null, TimeSpan.Zero, DateTimeOffset.UtcNow);
        }
    }

    private sealed class SimulatedTelemetry : IBatteryTelemetrySource
    {
        public SimulatedTelemetry(int percentage)
        {
            Percentage = percentage;
        }

        public int Percentage { get; set; }

        public ValueTask<BatteryTelemetry> ReadAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new BatteryTelemetry(Percentage, AcPowerState.Connected, BatteryChargingState.Charging, DateTimeOffset.UtcNow, "accelerated-simulation"));
    }

    private sealed class MemoryStore : IGuardianRuntimeStore
    {
        private GuardianRuntimeState? state;

        public ValueTask<GuardianRuntimeState?> LoadAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(state);

        public ValueTask SaveAsync(GuardianRuntimeState next, CancellationToken cancellationToken = default)
        {
            state = next;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class InstantClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
