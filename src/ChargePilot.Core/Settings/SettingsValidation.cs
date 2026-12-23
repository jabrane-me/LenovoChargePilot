namespace ChargePilot.Core;

public enum SettingsIssueSeverity
{
    Warning,
    Error,
}

public sealed record SettingsValidationIssue(
    string Code,
    string Message,
    SettingsIssueSeverity Severity,
    bool RequiresAcknowledgement = false);

public sealed record SettingsValidationResult(
    IReadOnlyList<SettingsValidationIssue> Errors,
    IReadOnlyList<SettingsValidationIssue> Warnings)
{
    public bool IsValid => Errors.Count == 0;

    public string DescribeErrors() => string.Join(
        Environment.NewLine,
        Errors.Select(static issue => $"{issue.Code}: {issue.Message}"));
}

public sealed class InvalidGuardianSettingsException : ArgumentException
{
    public InvalidGuardianSettingsException(SettingsValidationResult validation)
        : base($"Guardian settings are invalid:{Environment.NewLine}{validation.DescribeErrors()}")
    {
        Validation = validation;
    }

    public SettingsValidationResult Validation { get; }
}

public static class SettingsValidator
{
    private const int MaximumRestoreRetryCount = 5;
    private const int MaximumAgentRestartAttempts = 10;

    public static SettingsValidationResult Validate(
        GuardianSettings settings,
        int? observedConservationCeilingPercentage = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var errors = new List<SettingsValidationIssue>();
        var warnings = new List<SettingsValidationIssue>();

        void Error(string code, string message) => errors.Add(new(code, message, SettingsIssueSeverity.Error));
        void Warning(string code, string message, bool requiresAcknowledgement = false) =>
            warnings.Add(new(code, message, SettingsIssueSeverity.Warning, requiresAcknowledgement));

        if (settings.TargetPercentage is < 61 or >= 100)
        {
            Error("target.range", "TargetPercentage must be between 61 and 99.");
        }

        if (settings.BoostStartPercentage is < 0 or >= 100)
        {
            Error("boost-start.range", "BoostStartPercentage must be between 0 and 99.");
        }

        if (settings.StopLeadPercentage < 0)
        {
            Error("stop-lead.negative", "StopLeadPercentage must be zero or greater.");
        }

        if (settings.RechargeHysteresisPercentage <= settings.StopLeadPercentage)
        {
            Error(
                "hysteresis.order",
                "RechargeHysteresisPercentage must be greater than StopLeadPercentage.");
        }

        ChargeThresholds thresholds = settings.GetThresholds();
        if (thresholds.SecureTrigger > settings.TargetPercentage)
        {
            Error("secure-trigger.upper-bound", "SecureTrigger must be at or below TargetPercentage.");
        }

        if (thresholds.SecureTrigger < 0)
        {
            Error("secure-trigger.range", "SecureTrigger must not be negative.");
        }

        if (thresholds.ResumeTrigger < 0)
        {
            Error("resume-trigger.range", "ResumeTrigger must not be negative.");
        }

        if (settings.BoostStartPercentage >= thresholds.SecureTrigger)
        {
            Error("boost-start.order", "BoostStartPercentage must be below SecureTrigger.");
        }

        if (thresholds.ResumeTrigger >= thresholds.SecureTrigger)
        {
            Error("resume-trigger.order", "ResumeTrigger must be below SecureTrigger.");
        }

        if (settings.TargetPercentage is >= 86 and <= 94)
        {
            Warning("target.high", "Targets from 86% through 94% carry elevated battery risk.");
        }
        else if (settings.TargetPercentage is >= 95 and < 100)
        {
            Warning(
                "target.critical",
                "Targets from 95% through 99% carry critical battery risk and require explicit acknowledgement.",
                requiresAcknowledgement: true);
            if (!settings.HighTargetAcknowledged)
            {
                Error(
                    "target.acknowledgement-required",
                    "HighTargetAcknowledged must be true before saving a target from 95% through 99%.");
            }
        }

        if (observedConservationCeilingPercentage is >= 0
            && settings.BoostStartPercentage > observedConservationCeilingPercentage.Value)
        {
            Warning(
                "boost-start.above-observed-ceiling",
                $"BoostStartPercentage {settings.BoostStartPercentage}% is above the observed " +
                $"Conservation ceiling {observedConservationCeilingPercentage.Value}%; the battery may never reach it naturally.");
        }

        RequirePositive(settings.ActivePollIntervalMilliseconds, "active-poll.interval", "ActivePollIntervalMilliseconds", Error);
        RequirePositive(settings.IdleAcPollIntervalMilliseconds, "idle-ac-poll.interval", "IdleAcPollIntervalMilliseconds", Error);
        RequirePositive(settings.OnBatteryPollIntervalMilliseconds, "on-battery-poll.interval", "OnBatteryPollIntervalMilliseconds", Error);
        RequirePositive(settings.NearTargetPollIntervalMilliseconds, "near-target-poll.interval", "NearTargetPollIntervalMilliseconds", Error);
        RequirePositive(settings.PowerStatusPollIntervalMilliseconds, "power-status-poll.interval", "PowerStatusPollIntervalMilliseconds", Error);
        RequirePositive(settings.ModeSettleDelayMilliseconds, "mode-settle.delay", "ModeSettleDelayMilliseconds", Error);
        RequirePositive(settings.ModeVerificationTimeoutMilliseconds, "mode-verification.timeout", "ModeVerificationTimeoutMilliseconds", Error);
        RequirePositive(settings.ModeWriteTimeoutMilliseconds, "mode-write.timeout", "ModeWriteTimeoutMilliseconds", Error);
        RequirePositive(settings.ConservationRestoreRetryDelayMilliseconds, "restore-retry.delay", "ConservationRestoreRetryDelayMilliseconds", Error);
        RequirePositive(settings.StartupInitializationDelayMilliseconds, "startup.delay", "StartupInitializationDelayMilliseconds", Error);
        RequirePositive(settings.ShutdownRestoreTimeoutMilliseconds, "shutdown.timeout", "ShutdownRestoreTimeoutMilliseconds", Error);
        RequirePositive(settings.TelemetryUnknownGracePeriodMilliseconds, "telemetry-unknown.grace", "TelemetryUnknownGracePeriodMilliseconds", Error);
        RequirePositive(settings.CriticalAlertRepeatSeconds, "critical-alert.repeat", "CriticalAlertRepeatSeconds", Error);
        RequirePositive(settings.NormalAlertRepeatSeconds, "normal-alert.repeat", "NormalAlertRepeatSeconds", Error);
        RequirePositive(settings.EngineHeartbeatSeconds, "heartbeat.interval", "EngineHeartbeatSeconds", Error);
        RequirePositive(settings.AgentRestartDelaySeconds, "agent-restart.delay", "AgentRestartDelaySeconds", Error);

        if (settings.ModeVerificationTimeoutMilliseconds < settings.ModeSettleDelayMilliseconds)
        {
            Error(
                "mode-verification.order",
                "ModeVerificationTimeoutMilliseconds must be at least ModeSettleDelayMilliseconds.");
        }

        if (settings.ShutdownRestoreTimeoutMilliseconds < settings.ModeSettleDelayMilliseconds)
        {
            Error(
                "shutdown-timeout.order",
                "ShutdownRestoreTimeoutMilliseconds must be at least ModeSettleDelayMilliseconds.");
        }

        if (settings.ConservationRestoreRetryCount is < 0 or > MaximumRestoreRetryCount)
        {
            Error(
                "restore-retry.count",
                $"ConservationRestoreRetryCount must be between 0 and {MaximumRestoreRetryCount}.");
        }

        if (settings.ChargePlateauWarningMinutes < 0)
        {
            Error("plateau-warning.range", "ChargePlateauWarningMinutes must be zero or greater.");
        }

        if (settings.DangerMarginPercentage is < 0 or >= 100)
        {
            Error("danger-margin.range", "DangerMarginPercentage must be between 0 and 99.");
        }

        if (settings.DangerThresholdPercentage is < 0 or >= 100)
        {
            Error("danger-threshold.range", "DangerThresholdPercentage must be between 0 and 99.");
        }

        if (settings.AgentMaximumRestartAttempts is < 0 or > MaximumAgentRestartAttempts)
        {
            Error(
                "agent-restart.count",
                $"AgentMaximumRestartAttempts must be between 0 and {MaximumAgentRestartAttempts}.");
        }

        return new SettingsValidationResult(errors, warnings);
    }

    private static void RequirePositive(
        int value,
        string code,
        string name,
        Action<string, string> addError)
    {
        if (value <= 0)
        {
            addError(code, $"{name} must be greater than zero.");
        }
    }
}
