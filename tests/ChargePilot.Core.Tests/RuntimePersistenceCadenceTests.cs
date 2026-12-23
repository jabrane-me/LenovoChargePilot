using ChargePilot.Core;

namespace ChargePilot.Core.Tests;

public sealed class RuntimePersistenceCadenceTests
{
    [Fact]
    public async Task UnchangedPollingDoesNotRewriteTheRuntimeJournalBeforeHeartbeat()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(55));
        var store = new FakeRuntimeStore();
        var clock = new TestClock();
        var engine = new GuardianEngine(
            GuardianTestData.Settings(),
            backend,
            telemetry,
            store,
            clock);

        await engine.InitializeAsync();
        int writesAfterInitialization = store.SaveCount;

        await engine.TickAsync("unchanged poll");
        await engine.TickAsync("unchanged poll");

        Assert.Equal(writesAfterInitialization, store.SaveCount);

        await clock.DelayAsync(TimeSpan.FromSeconds(engine.Settings.EngineHeartbeatSeconds));
        await engine.TickAsync("heartbeat poll");

        Assert.True(store.SaveCount > writesAfterInitialization);
    }
}
