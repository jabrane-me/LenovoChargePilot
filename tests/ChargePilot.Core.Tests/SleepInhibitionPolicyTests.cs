using ChargePilot.Core;

namespace ChargePilot.Core.Tests;

public sealed class SleepInhibitionPolicyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoostAcquiresSleepInhibitionBeforeStandardOrRapidWrite(bool rapid)
    {
        var inhibitor = new FakeSystemSleepInhibitor();
        var backend = new InhibitionObservingBackend(
            ChargingMode.Conservation,
            () => inhibitor.IsActive);
        var engine = CreateEngine(
            GuardianTestData.Settings(rapid: rapid, preventSleep: true),
            backend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(60)),
            inhibitor);

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.Equal(rapid ? GuardianState.BoostingRapid : GuardianState.BoostingStandard, result.RuntimeState.State);
        Assert.True(backend.SleepInhibitionWasActiveForProtectionReducingWrite);
        Assert.True(inhibitor.IsActive);
        Assert.Equal(1, inhibitor.ActivationCount);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task InhibitionStaysIdempotentUntilConservationIsVerifiedAtSecureTrigger()
    {
        var inhibitor = new FakeSystemSleepInhibitor();
        var backend = new InhibitionObservingBackend(ChargingMode.Conservation, () => inhibitor.IsActive);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(60));
        var engine = CreateEngine(GuardianTestData.Settings(preventSleep: true), backend, telemetry, inhibitor);

        await engine.InitializeAsync();
        telemetry.Current = GuardianTestData.Ac(78) with { ChargingState = BatteryChargingState.NotCharging };
        await engine.TickAsync();
        Assert.True(inhibitor.IsActive);
        Assert.Equal(1, inhibitor.ActivationCount);

        telemetry.Current = GuardianTestData.Ac(79);
        GuardianTickResult held = await engine.TickAsync();

        Assert.Equal(GuardianState.HoldingAtTarget, held.RuntimeState.State);
        Assert.False(inhibitor.IsActive);
        Assert.Equal(1, inhibitor.ReleaseCount);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task ActivationFailurePreventsProtectionReducingWriteAndStaysInConservation()
    {
        var inhibitor = new FakeSystemSleepInhibitor { FailActivation = true };
        var backend = new InhibitionObservingBackend(ChargingMode.Conservation, () => inhibitor.IsActive);
        var engine = CreateEngine(
            GuardianTestData.Settings(preventSleep: true),
            backend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(60)),
            inhibitor);

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.Equal(GuardianState.SleepInhibitionFailed, result.RuntimeState.State);
        Assert.DoesNotContain(ChargingMode.Normal, backend.RequestedModes);
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.False(inhibitor.IsActive);
        Assert.Equal("fake activation failure", engine.SleepInhibitionError);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task DisablingPreferenceReleasesInhibitionBeforePolicyContinues()
    {
        var inhibitor = new FakeSystemSleepInhibitor();
        var backend = new InhibitionObservingBackend(ChargingMode.Conservation, () => inhibitor.IsActive);
        var engine = CreateEngine(
            GuardianTestData.Settings(preventSleep: true),
            backend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(60)),
            inhibitor);
        await engine.InitializeAsync();

        GuardianTickResult result = await engine.ApplySettingsAsync(
            engine.Settings with { PreventSleepWhileBoostCharging = false });

        Assert.Equal(GuardianState.BoostingStandard, result.RuntimeState.State);
        Assert.False(inhibitor.IsActive);
        Assert.Equal(1, inhibitor.ReleaseCount);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task GuardianOffReleasesInhibitionWithoutWritingLenovoMode()
    {
        var inhibitor = new FakeSystemSleepInhibitor();
        var backend = new InhibitionObservingBackend(ChargingMode.Conservation, () => inhibitor.IsActive);
        var engine = CreateEngine(
            GuardianTestData.Settings(preventSleep: true),
            backend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(60)),
            inhibitor);
        await engine.InitializeAsync();
        int writeCount = backend.WriteCount;

        GuardianTickResult result = await engine.SetGuardianEnabledAsync(false);

        Assert.Equal(GuardianState.GuardianOffObserving, result.RuntimeState.State);
        Assert.Equal(writeCount, backend.WriteCount);
        Assert.False(inhibitor.IsActive);
        Assert.Equal(1, inhibitor.ReleaseCount);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task AcDisconnectRestoresConservationThenReleasesInhibition()
    {
        var inhibitor = new FakeSystemSleepInhibitor();
        var backend = new InhibitionObservingBackend(ChargingMode.Conservation, () => inhibitor.IsActive);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(60));
        var engine = CreateEngine(GuardianTestData.Settings(preventSleep: true), backend, telemetry, inhibitor);
        await engine.InitializeAsync();

        telemetry.Current = GuardianTestData.Ac(65) with
        {
            AcState = AcPowerState.Disconnected,
            ChargingState = BatteryChargingState.NotCharging,
        };
        GuardianTickResult result = await engine.TickAsync("AC disconnected");

        Assert.Equal(GuardianState.OnBatteryGuardianOn, result.RuntimeState.State);
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.False(inhibitor.IsActive);
        Assert.Equal(1, inhibitor.ReleaseCount);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task FailedConservationRestorationOnAcKeepsInhibitionActive()
    {
        var inhibitor = new FakeSystemSleepInhibitor();
        var backend = new InhibitionObservingBackend(ChargingMode.Conservation, () => inhibitor.IsActive);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(60));
        GuardianSettings settings = GuardianTestData.Settings(preventSleep: true) with
        {
            ConservationRestoreRetryCount = 0,
        };
        var engine = CreateEngine(settings, backend, telemetry, inhibitor);
        await engine.InitializeAsync();
        backend.FailConservationWrites = true;
        telemetry.Current = GuardianTestData.Ac(79);

        GuardianTickResult result = await engine.TickAsync("secure trigger");

        Assert.Equal(GuardianState.ProtectionRestoreFailed, result.RuntimeState.State);
        Assert.True(result.RuntimeState.ProtectionReduced);
        Assert.True(inhibitor.IsActive);
        Assert.Equal(0, inhibitor.ReleaseCount);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task LaterVerifiedConservationClearsJournalAndReleasesInhibitionAfterRestoreFault()
    {
        var inhibitor = new FakeSystemSleepInhibitor();
        var backend = new InhibitionObservingBackend(ChargingMode.Conservation, () => inhibitor.IsActive);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(60));
        GuardianSettings settings = GuardianTestData.Settings(preventSleep: true) with
        {
            ConservationRestoreRetryCount = 0,
        };
        var engine = CreateEngine(settings, backend, telemetry, inhibitor);
        await engine.InitializeAsync();
        backend.FailConservationWrites = true;
        telemetry.Current = GuardianTestData.Ac(79);
        await engine.TickAsync("secure trigger");

        backend.SetObservedMode(ChargingMode.Conservation);
        GuardianTickResult recovered = await engine.TickAsync("Conservation observed after fault");

        Assert.Equal(GuardianState.ProtectionRestoreFailed, recovered.RuntimeState.State);
        Assert.False(recovered.RuntimeState.ProtectionReduced);
        Assert.Null(recovered.RuntimeState.RequestedBoostMode);
        Assert.False(inhibitor.IsActive);
        Assert.Equal(1, inhibitor.ReleaseCount);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task UnknownAcKeepsInhibitionWhenConservationCannotBeRestored()
    {
        var inhibitor = new FakeSystemSleepInhibitor();
        var backend = new InhibitionObservingBackend(ChargingMode.Conservation, () => inhibitor.IsActive);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(60));
        GuardianSettings settings = GuardianTestData.Settings(preventSleep: true) with
        {
            ConservationRestoreRetryCount = 0,
        };
        var engine = CreateEngine(settings, backend, telemetry, inhibitor);
        await engine.InitializeAsync();
        backend.FailConservationWrites = true;
        telemetry.Current = BatteryTelemetry.Unknown(DateTimeOffset.UtcNow, "fake", "simulated telemetry loss");

        GuardianTickResult result = await engine.TickAsync("telemetry became unknown");

        Assert.Equal(GuardianState.ProtectionRestoreFailed, result.RuntimeState.State);
        Assert.True(result.RuntimeState.ProtectionReduced);
        Assert.True(inhibitor.IsActive);
        Assert.Equal(0, inhibitor.ReleaseCount);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task VerifiedReducedModeAcquiresInhibitionEvenWhenStartupRestoreFails()
    {
        var inhibitor = new FakeSystemSleepInhibitor();
        var backend = new InhibitionObservingBackend(ChargingMode.Normal, () => inhibitor.IsActive)
        {
            FailConservationWrites = true,
        };
        GuardianSettings settings = GuardianTestData.Settings(preventSleep: true) with
        {
            ConservationRestoreRetryCount = 0,
        };
        var engine = CreateEngine(
            settings,
            backend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(65)),
            inhibitor);

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.Equal(GuardianState.ProtectionRestoreFailed, result.RuntimeState.State);
        Assert.True(result.RuntimeState.ProtectionReduced);
        Assert.Equal(ChargingMode.Normal, result.RuntimeState.RequestedBoostMode);
        Assert.True(inhibitor.IsActive);
        Assert.Equal(1, inhibitor.ActivationCount);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task ControlledShutdownRestoresConservationAndReleasesInhibition()
    {
        var inhibitor = new FakeSystemSleepInhibitor();
        var backend = new InhibitionObservingBackend(ChargingMode.Conservation, () => inhibitor.IsActive);
        var engine = CreateEngine(
            GuardianTestData.Settings(preventSleep: true),
            backend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(60)),
            inhibitor);
        await engine.InitializeAsync();

        GuardianTickResult result = await engine.ShutdownAsync();

        Assert.Equal(GuardianState.ShuttingDown, result.RuntimeState.State);
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.False(inhibitor.IsActive);
        Assert.Equal(1, inhibitor.ReleaseCount);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task CompletedShutdownRejectsLateTicksAndSettingsChanges()
    {
        var inhibitor = new FakeSystemSleepInhibitor();
        var backend = new InhibitionObservingBackend(ChargingMode.Conservation, () => inhibitor.IsActive);
        var engine = CreateEngine(
            GuardianTestData.Settings(preventSleep: true),
            backend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(60)),
            inhibitor);
        await engine.InitializeAsync();
        await engine.ShutdownAsync();
        int writeCount = backend.WriteCount;

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.TickAsync("late tick"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.ApplySettingsAsync(
            engine.Settings with { TargetPercentage = 81 }));

        Assert.Equal(writeCount, backend.WriteCount);
        Assert.False(inhibitor.IsActive);
        await engine.DisposeAsync();
    }

    private static GuardianEngine CreateEngine(
        GuardianSettings settings,
        IChargingModeController backend,
        IBatteryTelemetrySource telemetry,
        ISystemSleepInhibitor inhibitor) => new(
            settings,
            backend,
            telemetry,
            new FakeRuntimeStore(),
            new TestClock(),
            sleepInhibitor: inhibitor);

    private sealed class InhibitionObservingBackend : IChargingModeController
    {
        private readonly Func<bool> inhibitionActive;

        public InhibitionObservingBackend(ChargingMode initialMode, Func<bool> inhibitionActive)
        {
            CurrentMode = initialMode;
            this.inhibitionActive = inhibitionActive;
        }

        public string Backend => "inhibition-observing-backend";
        public ChargingMode CurrentMode { get; private set; }
        public int WriteCount { get; private set; }
        public bool SleepInhibitionWasActiveForProtectionReducingWrite { get; private set; }
        public bool FailConservationWrites { get; set; }
        public List<ChargingMode> RequestedModes { get; } = [];
        public bool IsAvailable() => true;
        public void SetObservedMode(ChargingMode mode) => CurrentMode = mode;
        public ValueTask<ChargingCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ChargingCapabilities(true, true, true, true, Backend));
        public ValueTask<ModeReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ModeReadResult(true, true, CurrentMode, (int)CurrentMode, Backend, null, TimeSpan.Zero, DateTimeOffset.UtcNow));
        public ValueTask<ModeSetResult> SetAsync(ChargingMode mode, ModeWriteOptions options, CancellationToken cancellationToken = default)
        {
            WriteCount++;
            RequestedModes.Add(mode);
            if (mode is ChargingMode.Normal or ChargingMode.Rapid)
            {
                SleepInhibitionWasActiveForProtectionReducingWrite = inhibitionActive();
            }

            ChargingMode before = CurrentMode;
            bool failed = mode == ChargingMode.Conservation && FailConservationWrites;
            if (!failed)
            {
                CurrentMode = mode;
            }
            return ValueTask.FromResult(new ModeSetResult(
                mode, (int)mode, true, true, !failed, before, (int)before, CurrentMode, (int)CurrentMode,
                failed ? 0 : 1, Backend, failed ? "simulated Conservation failure" : null, TimeSpan.Zero, DateTimeOffset.UtcNow));
        }
        public async ValueTask<ModeVerificationResult> VerifyAsync(ChargingMode expectedMode, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            ModeReadResult read = await ReadAsync(cancellationToken);
            return new ModeVerificationResult(expectedMode, read.Mode == expectedMode, read.Mode, read.RawMode, Backend, null, TimeSpan.Zero, DateTimeOffset.UtcNow);
        }
    }
}
