namespace ChargePilot.Core;

public enum GuardianState
{
    GuardianOffObserving,
    Starting,
    ProtectedBelowBoostStart,
    PreparingStandardBoost,
    PreparingRapidBoost,
    BoostingStandard,
    BoostingRapid,
    SecuringAtTarget,
    HoldingAtTarget,
    WaitingForRechargeThreshold,
    OnBatteryGuardianOn,
    TelemetryUnknown,
    BackendUnavailable,
    SleepInhibitionFailed,
    ModeVerificationFailed,
    ProtectionRestoreFailed,
    ShuttingDown,
}
