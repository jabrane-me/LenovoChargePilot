namespace ChargePilot.Core;

public enum AcPowerState
{
    Connected,
    Disconnected,
    Unknown,
}

public enum BatteryChargingState
{
    Charging,
    NotCharging,
    Unknown,
}

public sealed record BatteryTelemetry(
    int? Percentage,
    AcPowerState AcState,
    BatteryChargingState ChargingState,
    DateTimeOffset ObservedAtUtc,
    string Source,
    string? Error = null)
{
    public bool? BatteryPresent { get; init; }

    public int? ChargeRateMilliwatts { get; init; }

    public int? RemainingCapacityMilliwattHours { get; init; }

    public int? FullChargeCapacityMilliwattHours { get; init; }

    public int? DesignCapacityMilliwattHours { get; init; }

    public double? BatteryHealthPercentage { get; init; }

    public int? CycleCount { get; init; }

    public int? VoltageMillivolts { get; init; }

    public double? TemperatureCelsius { get; init; }

    public int? EstimatedTimeRemainingSeconds { get; init; }

    public int? EstimatedTimeToTargetSeconds { get; init; }

    public bool HasValidPercentage => BatteryPresent != false && Percentage is >= 0 and <= 100;

    public bool HasKnownAcState => AcState is not AcPowerState.Unknown;

    public bool IsValidForAutomation => BatteryPresent != false && HasValidPercentage && HasKnownAcState;

    public static BatteryTelemetry Unknown(
        DateTimeOffset observedAtUtc,
        string source,
        string? error = null,
        bool? batteryPresent = null) =>
        new(null, AcPowerState.Unknown, BatteryChargingState.Unknown, observedAtUtc, source, error)
        {
            BatteryPresent = batteryPresent,
        };

    public static int? EstimateTimeToTargetSeconds(
        int? currentPercentage,
        int? targetPercentage,
        int? chargeRateMilliwatts,
        int? remainingCapacityMilliwattHours,
        int? fullChargeCapacityMilliwattHours)
    {
        if (currentPercentage is not int current
            || targetPercentage is not int target
            || target <= current
            || chargeRateMilliwatts is not int rateMw
            || rateMw < 100
            || fullChargeCapacityMilliwattHours is not int fullMwh
            || fullMwh <= 0
            || remainingCapacityMilliwattHours is not int remainingMwh
            || remainingMwh < 0)
        {
            return null;
        }

        double targetMwh = fullMwh * (target / 100.0);
        double neededMwh = targetMwh - remainingMwh;
        if (neededMwh <= 0)
        {
            return 0;
        }

        double seconds = (neededMwh / rateMw) * 3600.0;
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds > 86_400 * 7)
        {
            return null;
        }

        return (int)Math.Round(seconds, MidpointRounding.AwayFromZero);
    }
}
