using System.ComponentModel;
using ChargePilot.Core;

namespace ChargePilot.App;

/// <summary>
/// Reactive projection for the compact desktop widget ensuring every single tile,
/// icon, color, and label reflects verified Agent state (zero hardcoded stickers).
/// </summary>
public sealed class WidgetViewModel : ObservableObject
{
    private readonly MainViewModel main;

    public WidgetViewModel(MainViewModel main)
    {
        this.main = main;
        main.PropertyChanged += Main_PropertyChanged;
    }

    public int? BatteryValue => main.BatteryValue;
    public string BatteryDisplay => main.BatteryDisplay;
    public bool IsChargingOrBoosting => main.IsChargingOrBoosting;
    public SemanticTone StateTone => main.StateTone;
    public StateIconKind StateIcon => main.StateIcon;
    public string StateTitle => main.GuardianTitle;

    public string GuardianRowLabel => main.IsGuardianOn ? "Guardian On" : "Guardian Paused";
    public SemanticTone GuardianRowTone => main.GuardianTone;

    public ChargingMode? VerifiedMode => main.VerifiedMode;
    public string ModeRowLabel => main.ModeSummaryText;
    public string ModeRowDetail => main.RawModeSummaryText;
    public SemanticTone ModeRowTone => main.ModeTone;

    public AcPowerState AcState => main.AcState;
    public string PowerRowLabel => main.PowerSummaryText;
    public string PowerRowDetail => main.PowerRateDetailText;
    public SemanticTone PowerRowTone => main.PowerTone;

    public string TargetFooterText => main.TargetContextText;
    public bool WidgetPinned => main.WidgetPinned;

    public void SetPinned(bool pinned) => main.SetWidgetPinned(pinned);
    public void SetPosition(double left, double top) => main.SetWidgetPosition(left, top);
    public void HideWidget() => main.SetWidgetVisible(false);

    public void Detach()
    {
        main.PropertyChanged -= Main_PropertyChanged;
    }

    private void Main_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(string.Empty);
    }
}
