using ChargePilot.Core;

namespace ChargePilot.Core.Tests;

public sealed class UnverifiedModeReadSafetyTests
{
    [Fact]
    public async Task UnverifiedConservationLabelStillRequiresAConservationWriteAtStartup()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation)
        {
            ForceUnverifiedModeRead = true,
        };
        var engine = new GuardianEngine(
            GuardianTestData.Settings(),
            backend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(55)),
            new FakeRuntimeStore(),
            new TestClock());

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.Equal([ChargingMode.Conservation], backend.RequestedModes);
        Assert.Equal(GuardianState.ModeVerificationFailed, result.RuntimeState.State);
        Assert.Contains("initial native mode read", result.Summary, StringComparison.Ordinal);
    }
}


