using ChargePilot.Core;

namespace ChargePilot.App;

public static class PreviewScenarios
{
    public static AgentStatusSnapshot Create(string scenario)
    {
        string normalized = scenario.Trim().ToLowerInvariant();
        bool off = normalized == "guardian-off";
        bool rapid = normalized is "rapid" or "rapid-boost";
        bool fault = normalized is "fault" or "restore-failed" or "sleep-failed";
        bool startupMissing = normalized == "startup-missing";
        bool highCharge = normalized is "above-target"
            or "target-below-current"
            or "high-charge"
            or "battery-81"
            or "battery-99"
            or "full-charge"
            or "battery-100";
        int target = highCharge ? 75 : 80;

        GuardianSettings settings = GuardianSettings.Defaults with
        {
            GuardianEnabled = !off,
            TargetPercentage = target,
            BoostStartPercentage = normalized == "clustered" ? 76 : 60,
            RechargeHysteresisPercentage = normalized == "clustered" ? 2 : GuardianSettings.Defaults.RechargeHysteresisPercentage,
            RapidBoostEnabled = rapid,
        };

        DateTimeOffset now = DateTimeOffset.UtcNow;
        StartupHealth startupHealth = new(
            startupMissing ? StartupRegistrationState.Unhealthy : StartupRegistrationState.Enabled,
            !startupMissing,
            startupMissing
                ? "Start with Windows is enabled but the per-user Task Scheduler task is missing."
                : "Current-user startup task is registered.",
            now);

        ChargingCapabilities capabilities = new(true, true, true, true, "Lenovo PowerBattery.dll / CChargingMode");
        GuardianState state = normalized switch
        {
            "guardian-off" => GuardianState.GuardianOffObserving,
            "standard" => GuardianState.BoostingStandard,
            "rapid" or "rapid-boost" => GuardianState.BoostingRapid,
            "on-battery" => GuardianState.OnBatteryGuardianOn,
            "securing" => GuardianState.SecuringAtTarget,
            "above-target" or "target-below-current" or "high-charge" or "battery-81" or "battery-99" or "full-charge" or "battery-100" => GuardianState.WaitingForRechargeThreshold,
            "low-charge" or "battery-8" => GuardianState.ProtectedBelowBoostStart,
            "unknown" => GuardianState.TelemetryUnknown,
            "restore-failed" => GuardianState.ProtectionRestoreFailed,
            "sleep-failed" => GuardianState.SleepInhibitionFailed,
            "fault" => GuardianState.ModeVerificationFailed,
            _ => GuardianState.HoldingAtTarget,
        };

        ChargingMode? mode = normalized switch
        {
            "guardian-off" or "standard" => ChargingMode.Normal,
            "rapid" or "rapid-boost" => ChargingMode.Rapid,
            "securing" => ChargingMode.Conservation,
            "unknown" or "fault" or "restore-failed" => null,
            _ => ChargingMode.Conservation,
        };

        int? battery = normalized switch
        {
            "standard" => 68,
            "rapid" or "rapid-boost" => 72,
            "on-battery" => 64,
            "securing" => 79,
            "above-target" or "target-below-current" => 84,
            "high-charge" => 90,
            "battery-81" => 81,
            "battery-99" => 99,
            "full-charge" or "battery-100" => 100,
            "low-charge" or "battery-8" => 8,
            "clustered" => 79,
            "fault" => 81,
            "restore-failed" => 82,
            "sleep-failed" => 70,
            "unknown" => null,
            _ => 80,
        };

        bool hold = state is GuardianState.HoldingAtTarget or GuardianState.WaitingForRechargeThreshold or GuardianState.SecuringAtTarget;
        bool protectionReduced = state is GuardianState.BoostingStandard or GuardianState.BoostingRapid;
        AcPowerState acState = normalized == "on-battery" ? AcPowerState.Disconnected : AcPowerState.Connected;
        BatteryChargingState chargingState = normalized == "on-battery"
            ? BatteryChargingState.NotCharging
            : normalized == "unknown"
                ? BatteryChargingState.Unknown
                : normalized is "hold" or "above-target" or "target-below-current" or "high-charge" or "battery-81" or "battery-99" or "full-charge" or "battery-100"
                    ? BatteryChargingState.NotCharging
                    : BatteryChargingState.Charging;

        int secure = target - settings.StopLeadPercentage;
        int resume = target - settings.RechargeHysteresisPercentage;

        BatteryTelemetry telemetry = normalized == "unknown"
            ? BatteryTelemetry.Unknown(now, "Preview", "Battery telemetry unavailable")
            : CreatePreviewTelemetry(battery, target, acState, chargingState, rapid, now);

        IReadOnlyList<GuardianActivityEntry> activity = new[]
        {
            new GuardianActivityEntry(now.AddMinutes(-14), "startup", "Agent initialized and verified Lenovo PowerBattery backend.", GuardianState.Starting, ChargingMode.Conservation, null, battery, true),
            new GuardianActivityEntry(now.AddMinutes(-6), "transition", rapid ? "Entered Rapid boost session toward target." : "Verified Conservation baseline on AC power.", state, mode, rapid ? ChargingMode.Rapid : ChargingMode.Conservation, battery, !fault),
            new GuardianActivityEntry(now.AddSeconds(-12), "verify", fault ? "Direct read-back did not confirm requested mode." : "Direct Lenovo mode read-back verified.", state, mode, null, battery, !fault),
        };

        return new AgentStatusSnapshot(
            ProtocolVersion: "1",
            AgentProcessSessionIdentifier: "preview-agent",
            SettingsRevision: 12,
            CurrentSessionIdentifier: "preview-session",
            GuardianState: state,
            GuardianEnabled: !off,
            ProtectionReduced: protectionReduced,
            RequestedBoostMode: state == GuardianState.BoostingRapid ? ChargingMode.Rapid : state is GuardianState.BoostingStandard or GuardianState.SecuringAtTarget ? ChargingMode.Normal : null,
            LastVerifiedMode: mode,
            LastVerifiedRawMode: mode is null ? null : (int)mode,
            BatteryPercentage: battery,
            AcState: acState,
            ChargingState: chargingState,
            TargetPercentage: target,
            SecureTrigger: secure,
            ResumeTrigger: resume,
            TargetHoldActive: hold,
            LastCompletedTarget: hold ? target : null,
            ResumeBelowPercentage: hold ? resume : null,
            CompletedAtPercentage: hold ? secure : null,
            CompletedAtUtc: hold ? now.AddMinutes(-4) : null,
            HoldReason: hold ? "Secure trigger reached and Conservation was directly verified." : off ? "Guardian off - observation only." : null,
            LastSuccessfulConservationRestorationUtc: hold ? now.AddMinutes(-4) : now.AddMinutes(-14),
            HeartbeatTimestampUtc: now.AddSeconds(-2),
            UpdatedTimestampUtc: now.AddSeconds(-2),
            BackendAvailable: !fault && normalized != "unknown",
            Backend: "Lenovo PowerBattery.dll / CChargingMode",
            StartupHealth: startupHealth,
            BackendCapabilities: capabilities,
            RuntimeJournalWarning: normalized switch
            {
                "fault" => "The native mode read was not verified; automatic control is paused.",
                "restore-failed" => "Conservation could not be directly verified after the protection restore attempt.",
                "sleep-failed" => "Could not acquire the Windows system sleep lock during boost.",
                "unknown" => "Battery telemetry is unavailable; automatic control is paused.",
                _ => null,
            },
            Settings: settings,
            SleepInhibitionActive: protectionReduced && settings.PreventSleepWhileBoostCharging,
            SleepInhibitionError: normalized == "sleep-failed" ? "PowerSetRequest failed." : null,
            Telemetry: telemetry,
            SettingsWarning: null,
            ChargePlateauDetected: false,
            ChargePlateauDetail: null,
            HighChargeDangerActive: false,
            ModernStandbyDetected: true,
            CanClearFault: fault,
            RecentActivity: activity);
    }

    private static BatteryTelemetry CreatePreviewTelemetry(
        int? battery,
        int target,
        AcPowerState acState,
        BatteryChargingState chargingState,
        bool rapid,
        DateTimeOffset now)
    {
        const int designMwh = 45_000;
        const int fullMwh = 42_300;
        int? remainingMwh = battery is int pct ? (int)Math.Round(fullMwh * (pct / 100.0)) : null;
        int? rateMw = acState == AcPowerState.Disconnected
            ? -12_400
            : chargingState == BatteryChargingState.Charging
                ? (rapid ? 54_800 : 28_600)
                : 0;
        int? timeToTarget = BatteryTelemetry.EstimateTimeToTargetSeconds(battery, target, rateMw, remainingMwh, fullMwh);
        int? timeRemaining = acState == AcPowerState.Disconnected && remainingMwh is int rem
            ? (int)Math.Round((rem / 12_400.0) * 3600.0)
            : null;

        return new BatteryTelemetry(battery, acState, chargingState, now, "Preview")
        {
            BatteryPresent = true,
            ChargeRateMilliwatts = rateMw,
            RemainingCapacityMilliwattHours = remainingMwh,
            FullChargeCapacityMilliwattHours = fullMwh,
            DesignCapacityMilliwattHours = designMwh,
            BatteryHealthPercentage = Math.Round((fullMwh / (double)designMwh) * 100.0, 1),
            CycleCount = 142,
            VoltageMillivolts = 11_820,
            TemperatureCelsius = rapid ? 34.2 : 29.8,
            EstimatedTimeRemainingSeconds = timeRemaining,
            EstimatedTimeToTargetSeconds = timeToTarget,
        };
    }
}
