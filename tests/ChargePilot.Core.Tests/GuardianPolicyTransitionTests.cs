using ChargePilot.Core;

namespace ChargePilot.Core.Tests;

public sealed class GuardianPolicyTransitionTests
{
    [Fact]
    public async Task StartingAtOrAboveTargetSecuresConservationAndCreatesHold()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var engine = new GuardianEngine(
            GuardianTestData.Settings(),
            backend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(85)),
            new FakeRuntimeStore(),
            new TestClock());

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.Equal(0, backend.WriteCount);
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.Equal(GuardianState.HoldingAtTarget, result.RuntimeState.State);
        Assert.True(result.RuntimeState.TargetHoldActive);
        Assert.Equal(80, result.RuntimeState.LastCompletedTarget);
    }

    [Fact]
    public async Task TargetHoldSurvivesAnAgentRestart()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(61));
        var store = new FakeRuntimeStore();
        GuardianSettings settings = GuardianTestData.Settings();
        var firstEngine = new GuardianEngine(settings, backend, telemetry, store, new TestClock());

        await firstEngine.InitializeAsync();
        telemetry.Current = GuardianTestData.Ac(79);
        await firstEngine.TickAsync("complete target");
        int writesAtHold = backend.WriteCount;
        await firstEngine.DisposeAsync();

        telemetry.Current = GuardianTestData.Ac(78);
        var restarted = new GuardianEngine(settings, backend, telemetry, store, new TestClock());
        GuardianTickResult result = await restarted.InitializeAsync();

        Assert.True(result.RuntimeState.TargetHoldActive);
        Assert.Equal(GuardianState.HoldingAtTarget, result.RuntimeState.State);
        Assert.Equal(writesAtHold, backend.WriteCount);
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
    }

    [Fact]
    public async Task ACReconnectAboveResumeThresholdDoesNotClearTargetHold()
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
        await engine.TickAsync("complete target");
        int writesAtHold = backend.WriteCount;

        telemetry.Current = new BatteryTelemetry(
            78,
            AcPowerState.Disconnected,
            BatteryChargingState.NotCharging,
            DateTimeOffset.UtcNow,
            "fake");
        await engine.TickAsync("disconnect during hold");

        telemetry.Current = GuardianTestData.Ac(78);
        GuardianTickResult reconnected = await engine.TickAsync("reconnect above resume threshold");

        Assert.True(reconnected.RuntimeState.TargetHoldActive);
        Assert.Equal(GuardianState.HoldingAtTarget, reconnected.RuntimeState.State);
        Assert.Equal(writesAtHold, backend.WriteCount);
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
    }

    [Fact]
    public async Task ChangingRapidBoostDuringAnActiveSessionSwitchesAndVerifiesMode()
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
        GuardianTickResult result = await engine.ApplySettingsAsync(
            engine.Settings with { RapidBoostEnabled = true });

        Assert.Equal([ChargingMode.Normal, ChargingMode.Rapid], backend.RequestedModes);
        Assert.Equal(ChargingMode.Rapid, backend.CurrentMode);
        Assert.Equal(GuardianState.BoostingRapid, result.RuntimeState.State);
    }

    [Fact]
    public async Task LoweringTargetDuringBoostSecuresImmediately()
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
        telemetry.Current = GuardianTestData.Ac(75);
        GuardianTickResult result = await engine.ApplySettingsAsync(
            engine.Settings with { TargetPercentage = 70 });

        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.True(result.RuntimeState.TargetHoldActive);
        Assert.Equal(70, result.RuntimeState.LastCompletedTarget);
        Assert.Equal(GuardianState.HoldingAtTarget, result.RuntimeState.State);
    }

    [Fact]
    public async Task RaisingTargetExplicitlyClearsTheOldHold()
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
        await engine.TickAsync("complete target");

        GuardianTickResult result = await engine.ApplySettingsAsync(
            engine.Settings with { TargetPercentage = 85 });

        Assert.False(result.RuntimeState.TargetHoldActive);
        Assert.Equal(ChargingMode.Normal, backend.CurrentMode);
        Assert.Equal(GuardianState.BoostingStandard, result.RuntimeState.State);
    }
}
