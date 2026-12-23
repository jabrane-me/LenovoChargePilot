using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using ChargePilot.Core;

namespace ChargePilot.App;

public sealed class StateIconKindToGeometryConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string key = value is StateIconKind kind
            ? kind switch
            {
                StateIconKind.ProtectedShield => "StateMarkGeometry",
                StateIconKind.StandardBoost => "BoostUpGeometry",
                StateIconKind.RapidBoost => "BoltGeometry",
                StateIconKind.Paused => "PauseGeometry",
                StateIconKind.Attention => "WarningGeometry",
                StateIconKind.Failure => "FailureGeometry",
                StateIconKind.OnBattery => "BatteryOutlineGeometry",
                _ => "ShieldGeometry",
            }
            : "ShieldGeometry";

        return System.Windows.Application.Current?.TryFindResource(key) as Geometry;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class AcStateToIconGeometryConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string key = value is AcPowerState acState
            ? acState switch
            {
                AcPowerState.Connected => "PlugGeometry",
                AcPowerState.Disconnected => "BatteryOutlineGeometry",
                _ => "WarningGeometry",
            }
            : "PlugGeometry";

        return System.Windows.Application.Current?.TryFindResource(key) as Geometry;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class StartupToneToIconGeometryConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string key = value is SemanticTone tone
            ? tone switch
            {
                SemanticTone.Success => "HealthyCheckGeometry",
                SemanticTone.Neutral => "ShieldGeometry",
                _ => "WarningGeometry",
            }
            : "ShieldGeometry";

        return System.Windows.Application.Current?.TryFindResource(key) as Geometry;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ModeToIconGeometryConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string key = value is ChargingMode mode
            ? mode switch
            {
                ChargingMode.Conservation => "StateMarkGeometry",
                ChargingMode.Rapid => "BoltGeometry",
                ChargingMode.Normal => "BoostUpGeometry",
                _ => "ShieldGeometry",
            }
            : "WarningGeometry";

        return System.Windows.Application.Current?.TryFindResource(key) as Geometry;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
