using ChargePilot.Core;

namespace ChargePilot.Core.Tests;

public sealed class SafeSleepTests
{
    [Fact]
    public async Task SafeSleepRestoresConservationBeforeRequestingSleep()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(60));
        var inhibitor = new FakeSystemSleepInhibitor();
        var controller = new FakeSystemSleepController();
        var engine = new GuardianEngine(
            GuardianTestData.Settings(preventSleep: true),
            backend,
            telemetry,
            new FakeRuntimeStore(),
            new TestClock(),
            sleepInhibitor: inhibitor,
            sleepController: controller);

        await engine.InitializeAsync();
        telemetry.Current = GuardianTestData.Ac(70);
        await engine.TickAsync("active boost");
        Assert.Equal(ChargingMode.Normal, backend.CurrentMode);
        Assert.True(inhibitor.IsActive);

        SafeSleepPreparationResult preparation = await engine.PrepareSafeSleepAsync();

        Assert.True(preparation.Eligible);
        Assert.True(preparation.ConservationVerified);
        Assert.True(preparation.Prepared);
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.False(inhibitor.IsActive);
        Assert.True(engine.SafeSleepPrepared);
        Assert.Equal(0, controller.RequestCount);

        Assert.True(await engine.RequestPreparedSleepAsync());
        Assert.Equal(1, controller.RequestCount);
        Assert.False(engine.SafeSleepPrepared);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task SafeSleepIsRejectedOutsideActiveAcBoostWindowWithoutWriting()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(50));
        var controller = new FakeSystemSleepController();
        var engine = new GuardianEngine(
            GuardianTestData.Settings(),
            backend,
            telemetry,
            new FakeRuntimeStore(),
            new TestClock(),
            sleepController: controller);

        await engine.InitializeAsync();
        int writes = backend.WriteCount;

        SafeSleepPreparationResult preparation = await engine.PrepareSafeSleepAsync();

        Assert.False(preparation.Eligible);
        Assert.False(preparation.Prepared);
        Assert.Equal(writes, backend.WriteCount);
        Assert.Equal(0, controller.RequestCount);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task FailedConservationVerificationNeverRequestsSleep()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(60));
        var controller = new FakeSystemSleepController();
        var engine = new GuardianEngine(
            GuardianTestData.Settings() with { ConservationRestoreRetryCount = 0 },
            backend,
            telemetry,
            new FakeRuntimeStore(),
            new TestClock(),
            sleepController: controller);

        await engine.InitializeAsync();
        telemetry.Current = GuardianTestData.Ac(70);
        await engine.TickAsync("active boost");
        backend.ForceReadBackMismatch = true;

        SafeSleepPreparationResult preparation = await engine.PrepareSafeSleepAsync();

        Assert.True(preparation.Eligible);
        Assert.False(preparation.ConservationVerified);
        Assert.False(preparation.Prepared);
        Assert.Equal(0, controller.RequestCount);
        await engine.DisposeAsync();
    }
}
