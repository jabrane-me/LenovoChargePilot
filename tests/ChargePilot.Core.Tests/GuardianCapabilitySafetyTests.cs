using ChargePilot.Core;

namespace ChargePilot.Core.Tests;

public sealed class GuardianCapabilitySafetyTests
{
    [Fact]
    public async Task MissingConservationCapabilityNeverAttemptsAWrite()
    {
        var backend = new FakeChargingModeController(ChargingMode.Normal)
        {
            CanSetConservation = false,
        };
        var engine = new GuardianEngine(
            GuardianTestData.Settings(),
            backend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(61)),
            new FakeRuntimeStore(),
            new TestClock());

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.Equal(0, backend.WriteCount);
        Assert.Equal(ChargingMode.Normal, backend.CurrentMode);
        Assert.Equal(GuardianState.ProtectionRestoreFailed, result.RuntimeState.State);
        Assert.Contains("Conservation", result.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsupportedConfiguredBoostFallsBackToConservation(bool rapid)
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        if (rapid)
        {
            backend.CanSetRapid = false;
        }
        else
        {
            backend.CanSetNormal = false;
        }

        var engine = new GuardianEngine(
            GuardianTestData.Settings(rapid: rapid),
            backend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(61)),
            new FakeRuntimeStore(),
            new TestClock());

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.Equal(0, backend.WriteCount);
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.DoesNotContain(
            backend.RequestedModes,
            mode => mode is ChargingMode.Normal or ChargingMode.Rapid);
        Assert.Equal(GuardianState.BackendUnavailable, result.RuntimeState.State);
        Assert.Contains("unavailable", result.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MissingReadCapabilityUsesOneBoundedConservationFallbackAndNeverBoosts()
    {
        var backend = new FakeChargingModeController(ChargingMode.Normal)
        {
            CanRead = false,
        };
        var engine = new GuardianEngine(
            GuardianTestData.Settings(),
            backend,
            new FakeBatteryTelemetrySource(GuardianTestData.Ac(61)),
            new FakeRuntimeStore(),
            new TestClock());

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.Equal(1, backend.WriteCount);
        Assert.Equal([ChargingMode.Conservation], backend.RequestedModes);
        Assert.Equal(ChargingMode.Conservation, backend.CurrentMode);
        Assert.Equal(GuardianState.ModeVerificationFailed, result.RuntimeState.State);
    }
}
