using ChargePilot.Lenovo.PowerBattery;

namespace ChargePilot.Probe.PowerBattery;

internal sealed record LiveWriteSafetyDecision(bool IsAllowed, string? Failure)
{
    public static LiveWriteSafetyDecision Allow() => new(true, null);

    public static LiveWriteSafetyDecision Deny(string failure) => new(false, failure);
}

internal static class LiveWriteSafetyGate
{
    public static LiveWriteSafetyDecision Evaluate(
        PowerBatteryChargeMode requestedMode,
        BatteryPowerStatus battery,
        int? testThreshold,
        bool confirmsProtectionReducingWrite)
    {
        if (battery.Percentage is null)
        {
            return LiveWriteSafetyDecision.Deny("The battery percentage is unknown; no write was attempted.");
        }

        if (testThreshold is null)
        {
            return LiveWriteSafetyDecision.Deny("A live write requires --test-threshold <1-99>.");
        }

        if (battery.Percentage.Value >= testThreshold.Value)
        {
            return LiveWriteSafetyDecision.Deny(
                $"Battery percentage {battery.Percentage}% is not strictly below test threshold {testThreshold}%.");
        }

        if (requestedMode is PowerBatteryChargeMode.Normal or PowerBatteryChargeMode.Rapid
            && !confirmsProtectionReducingWrite)
        {
            return LiveWriteSafetyDecision.Deny("Normal and Rapid require --confirm-protection-reducing-write.");
        }

        return LiveWriteSafetyDecision.Allow();
    }
}
