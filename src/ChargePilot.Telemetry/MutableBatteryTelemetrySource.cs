using ChargePilot.Core;

namespace ChargePilot.Telemetry;

/// <summary>
/// Deterministic telemetry source for accelerated simulations and integration
/// tests. It has no Windows or hardware dependency.
/// </summary>
public sealed class MutableBatteryTelemetrySource : IBatteryTelemetrySource
{
    private volatile BatteryTelemetry current;

    public MutableBatteryTelemetrySource(BatteryTelemetry initial)
    {
        ArgumentNullException.ThrowIfNull(initial);
        current = initial;
    }

    public BatteryTelemetry Current => current;

    public void Set(BatteryTelemetry next)
    {
        ArgumentNullException.ThrowIfNull(next);
        current = next;
    }

    public ValueTask<BatteryTelemetry> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(current);
    }
}
