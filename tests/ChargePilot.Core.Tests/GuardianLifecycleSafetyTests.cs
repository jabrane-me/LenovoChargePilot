using ChargePilot.Core;

namespace ChargePilot.Core.Tests;

public sealed class GuardianLifecycleSafetyTests
{
    [Fact]
    public async Task TargetHoldIsNotClearedBelowResumeWhileAcIsDisconnected()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(61));
        var engine = new GuardianEngine(
            GuardianTestData.Settings(),
            backend,
            telemetry,
            new FakeRuntimeStore(),
            new TestClock());

        await engine.InitializeAsync();
        telemetry.Current = GuardianTestData.Ac(79);
        GuardianTickResult secured = await engine.TickAsync("secure target");
        Assert.True(secured.RuntimeState.TargetHoldActive);

        telemetry.Current = new BatteryTelemetry(
            74,
            AcPowerState.Disconnected,
            BatteryChargingState.NotCharging,
            DateTimeOffset.UtcNow,
            "fake");
        GuardianTickResult onBattery = await engine.TickAsync("AC disconnected below resume threshold");

        Assert.True(onBattery.RuntimeState.TargetHoldActive);
        Assert.Equal(GuardianState.OnBatteryGuardianOn, onBattery.RuntimeState.State);
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.Equal(
            [ChargingMode.Normal, ChargingMode.Conservation],
            backend.RequestedModes);
    }

    [Fact]
    public async Task AvailableControllerWithUnknownModeReadFallsTowardConservation()
    {
        var backend = new ModeReadUnavailableBackend();
        var engine = new GuardianEngine(
            GuardianTestData.Settings(),
            backend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(61)),
            new FakeRuntimeStore(),
            new TestClock());

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.Equal(1, backend.ConservationWriteCount);
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.DoesNotContain(backend.RequestedModes, mode => mode is ChargingMode.Normal or ChargingMode.Rapid);
        Assert.Equal(GuardianState.ModeVerificationFailed, result.RuntimeState.State);
    }

    [Fact]
    public async Task ShutdownRestoresConservationForAnActiveBoostSession()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(61));
        var engine = new GuardianEngine(
            GuardianTestData.Settings(),
            backend,
            telemetry,
            new FakeRuntimeStore(),
            new TestClock());

        GuardianTickResult started = await engine.InitializeAsync();
        Assert.Equal(GuardianState.BoostingStandard, started.RuntimeState.State);
        Assert.Equal(ChargingMode.Normal, backend.CurrentMode);

        GuardianTickResult stopped = await engine.ShutdownAsync();

        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.False(stopped.RuntimeState.ProtectionReduced);
        Assert.Equal(GuardianState.ShuttingDown, stopped.RuntimeState.State);
        Assert.Equal(
            [ChargingMode.Normal, ChargingMode.Conservation],
            backend.RequestedModes);
    }

    private sealed class ModeReadUnavailableBackend : IChargingModeController
    {
        public string Backend => "mode-read-unavailable";
        public ChargingMode CurrentMode { get; private set; } = ChargingMode.Normal;
        public int ConservationWriteCount { get; private set; }
        public List<ChargingMode> RequestedModes { get; } = [];

        public bool IsAvailable() => true;

        public ValueTask<ChargingCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ChargingCapabilities(true, true, true, true, Backend));

        public ValueTask<ModeReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ModeReadResult(
                Available: false,
                Verified: false,
                Mode: null,
                RawMode: null,
                Backend: Backend,
                Error: "simulated mode read failure",
                Elapsed: TimeSpan.Zero,
                ObservedAtUtc: DateTimeOffset.UtcNow));

        public ValueTask<ModeSetResult> SetAsync(
            ChargingMode mode,
            ModeWriteOptions options,
            CancellationToken cancellationToken = default)
        {
            RequestedModes.Add(mode);
            if (mode == ChargingMode.Conservation)
            {
                ConservationWriteCount++;
            }

            ChargingMode before = CurrentMode;
            CurrentMode = mode;
            return ValueTask.FromResult(new ModeSetResult(
                mode,
                (int)mode,
                WriteAttempted: true,
                WriteAccepted: true,
                ReadBackVerified: true,
                BeforeMode: before,
                BeforeRawMode: (int)before,
                ReadBackMode: mode,
                ReadBackRawMode: (int)mode,
                NativeReturnCode: 1,
                Backend,
                Error: null,
                Elapsed: TimeSpan.Zero,
                CompletedAtUtc: DateTimeOffset.UtcNow));
        }

        public ValueTask<ModeVerificationResult> VerifyAsync(
            ChargingMode expectedMode,
            TimeSpan timeout,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ModeVerificationResult(
                expectedMode,
                false,
                null,
                null,
                Backend,
                "simulated mode read failure",
                TimeSpan.Zero,
                DateTimeOffset.UtcNow));
    }
}


