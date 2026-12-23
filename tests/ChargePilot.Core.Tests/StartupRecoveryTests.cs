using ChargePilot.Core;

namespace ChargePilot.Core.Tests;

public sealed class StartupRecoveryTests
{
    [Fact]
    public async Task StaleReducedProtectionJournalIsRecoveredWhenGuardianIsOn()
    {
        var backend = new FakeChargingModeController(ChargingMode.Conservation);
        var telemetry = new FakeBatteryTelemetrySource(GuardianTestData.Ac(55));
        var store = new PreloadedRuntimeStore(
            GuardianRuntimeState.CreateNew(DateTimeOffset.UtcNow, "previous-agent") with
            {
                State = GuardianState.ModeVerificationFailed,
                GuardianEnabled = true,
                ProtectionReduced = true,
                RequestedBoostMode = ChargingMode.Normal,
                LastVerifiedLenovoMode = ChargingMode.Normal,
                LastVerifiedRawMode = 0,
            });
        var engine = new GuardianEngine(
            GuardianTestData.Settings(),
            backend,
            telemetry,
            store,
            new TestClock());

        GuardianTickResult result = await engine.InitializeAsync();

        Assert.False(result.RuntimeState.ProtectionReduced);
        Assert.Equal(GuardianState.ProtectedBelowBoostStart, result.RuntimeState.State);
        Assert.Equal(0, backend.WriteCount);
    }

    private sealed class PreloadedRuntimeStore : IGuardianRuntimeStore
    {
        public PreloadedRuntimeStore(GuardianRuntimeState state)
        {
            Current = state;
        }

        public GuardianRuntimeState Current { get; private set; }

        public ValueTask<GuardianRuntimeState?> LoadAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<GuardianRuntimeState?>(Current);

        public ValueTask SaveAsync(GuardianRuntimeState state, CancellationToken cancellationToken = default)
        {
            Current = state;
            return ValueTask.CompletedTask;
        }
    }
}
