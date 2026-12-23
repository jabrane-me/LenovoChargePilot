namespace ChargePilot.Lenovo.PowerBattery;

/// <summary>
/// Native values accepted by Lenovo's x64 PowerBattery.dll CChargingMode API.
/// These differ from the legacy PluginsContract values.
/// </summary>
internal enum PowerBatteryChargeMode
{
    Normal = 0,
    Conservation = 1,
    Rapid = 2,
}

internal static class PowerBatteryChargeModes
{
    public static bool TryFromRaw(int value, out PowerBatteryChargeMode mode)
    {
        mode = value switch
        {
            0 => PowerBatteryChargeMode.Normal,
            1 => PowerBatteryChargeMode.Conservation,
            2 => PowerBatteryChargeMode.Rapid,
            _ => default,
        };

        return value is 0 or 1 or 2;
    }

    public static string DisplayName(this PowerBatteryChargeMode mode) => mode switch
    {
        PowerBatteryChargeMode.Normal => "Normal",
        PowerBatteryChargeMode.Conservation => "Conservation",
        PowerBatteryChargeMode.Rapid => "Rapid",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown PowerBattery charging mode."),
    };
}
