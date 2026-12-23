namespace ChargePilot.Core;

public sealed record GuardianSettings
{
    public const int CurrentSchemaVersion = 2;

    public bool GuardianEnabled { get; init; }
    public bool StartWithWindows { get; init; } = true;
    // Optional convenience lease. The explicit Sleep safely action remains
    // available during an active boost regardless of this preference.
    public bool PreventSleepWhileBoostCharging { get; init; }
    public int TargetPercentage { get; init; } = 80;
    public int BoostStartPercentage { get; init; } = 60;
    public int StopLeadPercentage { get; init; } = 1;
    public int RechargeHysteresisPercentage { get; init; } = 5;
    public bool RapidBoostEnabled { get; init; }
    public bool HighTargetAcknowledged { get; init; }

    public int ActivePollIntervalMilliseconds { get; init; } = 15_000;
    public int IdleAcPollIntervalMilliseconds { get; init; } = 30_000;
    public int OnBatteryPollIntervalMilliseconds { get; init; } = 60_000;
    public int NearTargetPollIntervalMilliseconds { get; init; } = 5_000;
    public int PowerStatusPollIntervalMilliseconds { get; init; } = 1_000;
    public int ModeSettleDelayMilliseconds { get; init; } = 750;
    public int ModeVerificationTimeoutMilliseconds { get; init; } = 5_000;
    public int ModeWriteTimeoutMilliseconds { get; init; } = 5_000;
    public int ConservationRestoreRetryCount { get; init; } = 2;
    public int ConservationRestoreRetryDelayMilliseconds { get; init; } = 1_000;
    public int StartupInitializationDelayMilliseconds { get; init; } = 1_500;
    public int ShutdownRestoreTimeoutMilliseconds { get; init; } = 5_000;
    public int TelemetryUnknownGracePeriodMilliseconds { get; init; } = 15_000;
    public int ChargePlateauWarningMinutes { get; init; } = 15;
    public int DangerMarginPercentage { get; init; } = 5;
    public int DangerThresholdPercentage { get; init; } = 90;
    public int CriticalAlertRepeatSeconds { get; init; } = 300;
    public int NormalAlertRepeatSeconds { get; init; } = 900;
    public int EngineHeartbeatSeconds { get; init; } = 30;
    public int AgentRestartDelaySeconds { get; init; } = 5;
    public int AgentMaximumRestartAttempts { get; init; } = 3;

    public ChargeThresholds GetThresholds() => new(
        TargetPercentage,
        TargetPercentage - StopLeadPercentage,
        TargetPercentage - RechargeHysteresisPercentage);

    public SettingsValidationResult Validate(int? observedConservationCeilingPercentage = null) =>
        SettingsValidator.Validate(this, observedConservationCeilingPercentage);

    public static GuardianSettings Defaults { get; } = new();
}

public sealed record ChargeThresholds(
    int TargetPercentage,
    int SecureTrigger,
    int ResumeTrigger);
