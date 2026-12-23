using ChargePilot.Core;
using ChargePilot.Engine;
using ChargePilot.Telemetry;

namespace ChargePilot.Engine.Tests;

public sealed class PowerStatusChangeMonitorTests
{
    [Fact]
    public async Task SignalsWhenReadOnlyPowerTelemetryChanges()
    {
        var source = new MutableBatteryTelemetrySource(Telemetry(55, AcPowerState.Disconnected, BatteryChargingState.NotCharging));
        await using var monitor = new PowerStatusChangeMonitor(
            source,
            () => TimeSpan.FromMilliseconds(5));

        source.Set(Telemetry(55, AcPowerState.Connected, BatteryChargingState.Charging));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await monitor.WaitAsync(timeout.Token);
    }

    private static BatteryTelemetry Telemetry(
        int percentage,
        AcPowerState acState,
        BatteryChargingState chargingState) =>
        new(percentage, acState, chargingState, DateTimeOffset.UtcNow, "test");
}
