namespace ChargePilot.Core;

/// <summary>
/// The three mutually exclusive Lenovo charging modes used by ChargePilot.
/// The numeric values intentionally match the verified PowerBattery ABI.
/// </summary>
public enum ChargingMode
{
    Normal = 0,
    Conservation = 1,
    Rapid = 2,
}

public static class ChargingModeExtensions
{
    public static bool IsProtectionReducing(this ChargingMode mode) =>
        mode is ChargingMode.Normal or ChargingMode.Rapid;

    public static bool IsBoost(this ChargingMode mode) =>
        mode is ChargingMode.Normal or ChargingMode.Rapid;

    public static string DisplayName(this ChargingMode mode) => mode switch
    {
        ChargingMode.Normal => "Normal",
        ChargingMode.Conservation => "Conservation",
        ChargingMode.Rapid => "Rapid",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown charging mode."),
    };
}
