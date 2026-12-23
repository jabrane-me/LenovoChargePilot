using ChargePilot.Core;

namespace ChargePilot.Core.Tests;

public sealed class ProtectionWriteRetryTests
{
    [Fact]
    public async Task AFailedProtectionReducingWriteIsNotRepeatedOnTheNextPoll()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation)
        {
            ForceReadBackMismatch = true,
        };
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(61));
        var engine = new GuardianEngine(
            GuardianTestData.Settings(),
            backend,
            telemetry,
            new FakeRuntimeStore(),
            new TestClock());

        await engine.InitializeAsync();
        int writesAfterFailure = backend.WriteCount;

        GuardianTickResult nextPoll = await engine.TickAsync("after verification failure");

        Assert.Equal(writesAfterFailure, backend.WriteCount);
        Assert.Equal(GuardianState.ModeVerificationFailed, nextPoll.RuntimeState.State);
    }
}
