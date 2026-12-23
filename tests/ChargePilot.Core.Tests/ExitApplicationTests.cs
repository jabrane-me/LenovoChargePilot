using ChargePilot.Core;

namespace ChargePilot.Core.Tests;

public sealed class ExitApplicationTests
{
    [Theory]
    [InlineData(ChargingMode.Normal, 1)]
    [InlineData(ChargingMode.Rapid, 1)]
    [InlineData(ChargingMode.Conservation, 0)]
    public async Task ExplicitExitSecuresPausedGuardianWithoutRedundantWrites(ChargingMode mode, int writes)
    {
        var backend = new FakeChargingModeController(mode);
        await using var engine = new GuardianEngine(GuardianSettings.Defaults,
            backend, new FakeBatteryTelemetrySource(GuardianTestData.Ac(70)),
            new FakeRuntimeStore(), new TestClock());
        await engine.InitializeAsync();
        Assert.True(await engine.PrepareExitAsync());
        await engine.TickAsync();
        await engine.ShutdownAsync();
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.Equal(writes, backend.WriteCount);
        Assert.False(engine.Settings.GuardianEnabled);
    }

    [Fact]
    public async Task FailedRestorationDoesNotApproveExit()
    {
        var backend = new FakeChargingModeController(ChargingMode.Rapid) { ForceReadBackMismatch = true };
        await using var engine = new GuardianEngine(GuardianSettings.Defaults,
            backend, new FakeBatteryTelemetrySource(GuardianTestData.Ac(70)),
            new FakeRuntimeStore(), new TestClock());
        await engine.InitializeAsync();
        Assert.False(await engine.PrepareExitAsync());
        Assert.Equal(GuardianSettings.Defaults.ConservationRestoreRetryCount + 1, backend.WriteCount);
        Assert.All(backend.RequestedModes, mode => Assert.Equal(ChargingMode.Conservation, mode));
    }

    [Fact]
    public async Task EnabledGuardianCannotBoostAfterExitPreparation()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        await using var engine = new GuardianEngine(GuardianTestData.Settings(),
            backend, new FakeBatteryTelemetrySource(GuardianTestData.Ac(70)),
            new FakeRuntimeStore(), new TestClock());
        await engine.InitializeAsync();
        Assert.True(await engine.PrepareExitAsync());
        int writes = backend.WriteCount;
        await engine.TickAsync();
        Assert.Equal(writes, backend.WriteCount);
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
    }
}
