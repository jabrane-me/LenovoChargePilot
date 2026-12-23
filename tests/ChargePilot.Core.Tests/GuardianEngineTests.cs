using ChargePilot.Core;

namespace ChargePilot.Core.Tests;

public sealed class GuardianEngineTests
{
    [Theory]
    [InlineData(ChargingMode.Normal)]
    [InlineData(ChargingMode.Conservation)]
    [InlineData(ChargingMode.Rapid)]
    public async Task GuardianOffNeverWritesAndPreservesCurrentMode(ChargingMode currentMode)
    {
        var backend = new FakeChargingModeController(currentMode);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(80));
        var store = new FakeRuntimeStore();
        var engine = new GuardianEngine(
            GuardianTestData.Settings(enabled: false),
            backend,
            telemetry,
            store,
            new TestClock());

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.Equal(0, backend.WriteCount);
        Assert.Equal(currentMode, backend.CurrentMode);
        Assert.Equal(GuardianState.GuardianOffObserving, result.RuntimeState.State);
        if (currentMode is ChargingMode.Normal or ChargingMode.Rapid)
        {
            Assert.Contains("will not stop charging", result.Summary, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task GuardianOnStartupEstablishesConservationBeforeStandardBoost()
    {
        var backend = new FakeChargingModeController(ChargingMode.Normal);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(55));
        var engine = CreateEngine(backend, telemetry);

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.Equal([ChargingMode.Conservation], backend.RequestedModes);
        Assert.Equal(GuardianState.ProtectedBelowBoostStart, result.RuntimeState.State);
    }

    [Fact]
    public async Task CrossingBoostStartEntersNormalAndSecureTriggerCreatesHold()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(59));
        var engine = CreateEngine(backend, telemetry);

        await engine.InitializeAsync();
        telemetry.Current = GuardianTestData.Ac(61);
        GuardianTickResult boosting = await engine.TickAsync("battery crossed boost start");

        Assert.Equal(ChargingMode.Normal, backend.CurrentMode);
        Assert.Equal(GuardianState.BoostingStandard, boosting.RuntimeState.State);
        Assert.Single(boosting.ModeOperations);
        Assert.Equal(ChargingMode.Normal, boosting.ModeOperations[0].RequestedMode);

        telemetry.Current = GuardianTestData.Ac(79);
        GuardianTickResult secured = await engine.TickAsync("secure trigger reached");

        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.True(secured.RuntimeState.TargetHoldActive);
        Assert.Equal(75, secured.RuntimeState.ResumeBelowPercentage);
        Assert.Equal(GuardianState.HoldingAtTarget, secured.RuntimeState.State);
    }

    [Fact]
    public async Task TargetHoldBlocksRestartUntilRechargeThreshold()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(79));
        var engine = CreateEngine(backend, telemetry);

        await engine.InitializeAsync();
        int writesAfterSecure = backend.WriteCount;

        telemetry.Current = GuardianTestData.Ac(78);
        GuardianTickResult held = await engine.TickAsync("one percent below target");
        Assert.Equal(writesAfterSecure, backend.WriteCount);
        Assert.True(held.RuntimeState.TargetHoldActive);

        telemetry.Current = GuardianTestData.Ac(74);
        GuardianTickResult resumed = await engine.TickAsync("recharge threshold reached");
        Assert.Equal(ChargingMode.Normal, backend.CurrentMode);
        Assert.False(resumed.RuntimeState.TargetHoldActive);
        Assert.Equal(GuardianState.BoostingStandard, resumed.RuntimeState.State);
    }

    [Fact]
    public async Task RapidBoostUsesRapidModeAndCanBeDisabledWithoutClearingHold()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(61));
        var engine = CreateEngine(backend, telemetry, rapid: true);

        GuardianTickResult rapid = await engine.InitializeAsync();

        Assert.Equal(ChargingMode.Rapid, backend.CurrentMode);
        Assert.Equal(GuardianState.BoostingRapid, rapid.RuntimeState.State);

        telemetry.Current = GuardianTestData.Ac(79);
        await engine.TickAsync("secure rapid session");
        int writesAtHold = backend.WriteCount;

        GuardianTickResult changed = await engine.ApplySettingsAsync(
            engine.Settings with { RapidBoostEnabled = false });

        Assert.True(changed.RuntimeState.TargetHoldActive);
        Assert.Equal(writesAtHold, backend.WriteCount);
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
    }

    [Fact]
    public async Task GuardianOffDuringRapidLeavesRapidUnchanged()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(61));
        var engine = CreateEngine(backend, telemetry, rapid: true);
        await engine.InitializeAsync();
        int writesBeforeDisable = backend.WriteCount;

        GuardianTickResult result = await engine.SetGuardianEnabledAsync(false);

        Assert.Equal(ChargingMode.Rapid, backend.CurrentMode);
        Assert.Equal(writesBeforeDisable, backend.WriteCount);
        Assert.Equal(GuardianState.GuardianOffObserving, result.RuntimeState.State);
        Assert.Contains("will not stop charging", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownTelemetryFailsTowardConservationAndNeverStartsBoost()
    {
        var backend = new FakeChargingModeController(ChargingMode.Normal);
        var telemetry = new FakeBatteryTelemetrySource(BatteryTelemetry.Unknown(DateTimeOffset.UtcNow, "fake"));
        var engine = CreateEngine(backend, telemetry);

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.DoesNotContain(backend.RequestedModes, mode => mode is ChargingMode.Normal or ChargingMode.Rapid);
        Assert.Equal(GuardianState.TelemetryUnknown, result.RuntimeState.State);
    }

    [Fact]
    public async Task FailedProtectionReducingWriteIsRecordedAsUnverified()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation)
        {
            ForceReadBackMismatch = true,
        };
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(61));
        var engine = CreateEngine(backend, telemetry);

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.Equal(1, backend.WriteCount);
        Assert.Equal(GuardianState.ModeVerificationFailed, result.RuntimeState.State);
        Assert.False(result.ModeOperations[0].ReadBackVerified);
        Assert.Contains("no retry", result.Summary, StringComparison.Ordinal);
    }

    private static GuardianEngine CreateEngine(
        FakeChargingModeController backend,
        FakeBatteryTelemetrySource telemetry,
        bool rapid = false)
    {
        return new GuardianEngine(
            GuardianTestData.Settings(rapid: rapid),
            backend,
            telemetry,
            new FakeRuntimeStore(),
            new TestClock(),
            new RecordingEventSink());
    }
}
