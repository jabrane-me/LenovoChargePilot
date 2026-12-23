using System.Globalization;
using System.Text;
using ChargePilot.Core;

namespace ChargePilot.App;

/// <summary>
/// Single source of truth for semantic tones, icons, status copy, and read-only
/// telemetry formatting shared across MainWindow, WidgetWindow, DiagnosticsWindow,
/// TrayController, and NotificationCatalog.
/// </summary>
public static class StatusFormatter
{
    public const string Separator = " \u00B7 ";
    public const string EmDash = "\u2014";
    public const string LessThanOrEqual = "\u2264";

    public static bool StateIsFault(this AgentStatusSnapshot status) =>
        status.GuardianState is
            GuardianState.ModeVerificationFailed or
            GuardianState.ProtectionRestoreFailed or
            GuardianState.BackendUnavailable or
            GuardianState.SleepInhibitionFailed;

    public static bool IsTargetProtectionContext(AgentStatusSnapshot? status) =>
        status?.TargetHoldActive == true
        || status?.GuardianState is GuardianState.HoldingAtTarget or GuardianState.SecuringAtTarget;

    public static bool IsProtectedAtTarget(this AgentStatusSnapshot status) =>
        status.GuardianEnabled
        && IsTargetProtectionContext(status)
        && status.LastVerifiedMode == ChargingMode.Conservation
        && status.ChargingState == BatteryChargingState.NotCharging;

    public static bool IsProtectedState(AgentStatusSnapshot? status) =>
        status is not null
        && (status.IsProtectedAtTarget()
            || (status.GuardianEnabled
                && status.GuardianState == GuardianState.ProtectedBelowBoostStart
                && status.LastVerifiedMode == ChargingMode.Conservation));

    public static bool IsAboveTarget(AgentStatusSnapshot? status) =>
        status?.BatteryPercentage is int current
        && status.TargetPercentage is int target
        && current > target;

    public static bool IsChargingOrBoosting(AgentStatusSnapshot? status) =>
        status?.ChargingState == BatteryChargingState.Charging
        || status?.GuardianState is GuardianState.BoostingStandard or GuardianState.BoostingRapid;

    public static SemanticTone ResolveStateTone(AgentStatusSnapshot? status, bool isConnected)
    {
        if (!isConnected || status is null)
        {
            return SemanticTone.Warning;
        }

        if (status.StateIsFault() || status.HighChargeDangerActive)
        {
            return SemanticTone.Danger;
        }

        if (!status.GuardianEnabled)
        {
            return SemanticTone.Warning;
        }

        if (IsProtectedState(status))
        {
            return SemanticTone.Success;
        }

        if (status.GuardianState is GuardianState.SecuringAtTarget
                or GuardianState.TelemetryUnknown
                or GuardianState.Starting
            || status.ChargePlateauDetected
            || (IsTargetProtectionContext(status) && status.LastVerifiedMode != ChargingMode.Conservation)
            || (IsTargetProtectionContext(status) && status.ChargingState != BatteryChargingState.NotCharging))
        {
            return SemanticTone.Warning;
        }

        if (status.GuardianState is GuardianState.BoostingRapid or GuardianState.PreparingRapidBoost)
        {
            return SemanticTone.Rapid;
        }

        if (status.GuardianState is GuardianState.BoostingStandard or GuardianState.PreparingStandardBoost)
        {
            return SemanticTone.Accent;
        }

        return SemanticTone.Neutral;
    }

    public static StateIconKind ResolveStateIcon(AgentStatusSnapshot? status, bool isConnected)
    {
        if (!isConnected || status is null)
        {
            return StateIconKind.Attention;
        }

        if (status.StateIsFault() || status.HighChargeDangerActive)
        {
            return StateIconKind.Failure;
        }

        if (!status.GuardianEnabled)
        {
            return StateIconKind.Paused;
        }

        if (IsProtectedState(status))
        {
            return StateIconKind.ProtectedShield;
        }

        return status.GuardianState switch
        {
            GuardianState.BoostingRapid or GuardianState.PreparingRapidBoost => StateIconKind.RapidBoost,
            GuardianState.BoostingStandard or GuardianState.PreparingStandardBoost => StateIconKind.StandardBoost,
            GuardianState.OnBatteryGuardianOn => StateIconKind.OnBattery,
            GuardianState.SecuringAtTarget
                or GuardianState.TelemetryUnknown
                or GuardianState.Starting => StateIconKind.Attention,
            _ when status.ChargePlateauDetected => StateIconKind.Attention,
            _ => StateIconKind.NeutralShield,
        };
    }

    public static SemanticTone ResolveModeTone(ChargingMode? mode, bool isFault = false) => mode switch
    {
        ChargingMode.Conservation => SemanticTone.Success,
        ChargingMode.Normal => SemanticTone.Accent,
        ChargingMode.Rapid => SemanticTone.Rapid,
        _ => isFault ? SemanticTone.Danger : SemanticTone.Warning,
    };

    public static SemanticTone ResolvePowerTone(AcPowerState? acState) => acState switch
    {
        AcPowerState.Connected => SemanticTone.Accent,
        AcPowerState.Disconnected => SemanticTone.Neutral,
        _ => SemanticTone.Warning,
    };

    public static SemanticTone ResolveGuardianTone(AgentStatusSnapshot? status, bool isConnected)
    {
        if (!isConnected || status is null)
        {
            return SemanticTone.Warning;
        }

        return status.GuardianEnabled ? SemanticTone.Success : SemanticTone.Warning;
    }

    public static SemanticTone ResolveStartupTone(GuardianSettings settings, AgentStatusSnapshot? status)
    {
        if (!settings.StartWithWindows)
        {
            return SemanticTone.Neutral;
        }

        return status?.StartupHealth.IsHealthy == true
            ? SemanticTone.Success
            : SemanticTone.Warning;
    }

    public static string BuildGuardianTitle(AgentStatusSnapshot? status, bool isConnected)
    {
        if (!isConnected || status is null)
        {
            return "Agent unavailable";
        }

        if (status.StateIsFault())
        {
            return status.GuardianState switch
            {
                GuardianState.ModeVerificationFailed => "Mode verification failed",
                GuardianState.ProtectionRestoreFailed => "Protection not verified",
                GuardianState.BackendUnavailable => "Backend unavailable",
                GuardianState.SleepInhibitionFailed => "Sleep lock unavailable",
                _ => "Attention required",
            };
        }

        if (!status.GuardianEnabled)
        {
            return "Automatic control paused";
        }

        if (IsTargetProtectionContext(status))
        {
            if (status.LastVerifiedMode != ChargingMode.Conservation)
            {
                return "Conservation not verified";
            }

            return status.ChargingState switch
            {
                BatteryChargingState.NotCharging when IsAboveTarget(status) => "Protected above target",
                BatteryChargingState.NotCharging => "Protected at target",
                BatteryChargingState.Charging => "Securing target",
                _ => "Conservation verified",
            };
        }

        return status.GuardianState switch
        {
            GuardianState.BoostingStandard => "Standard boost active",
            GuardianState.BoostingRapid => "Rapid boost active",
            GuardianState.PreparingStandardBoost => "Starting Standard boost",
            GuardianState.PreparingRapidBoost => "Starting Rapid boost",
            GuardianState.WaitingForRechargeThreshold => "Target hold active",
            GuardianState.OnBatteryGuardianOn => "On battery",
            GuardianState.ProtectedBelowBoostStart => "Protected below boost start",
            GuardianState.TelemetryUnknown => "Waiting for telemetry",
            GuardianState.Starting => "Starting Guardian",
            GuardianState.ShuttingDown => "Shutting down",
            _ => SplitWords(status.GuardianState.ToString()),
        };
    }

    /// <summary>
    /// Concise single-sentence verified-state summary shown under the hero state chip.
    /// Deliberately non-duplicative with BuildRailFooterText().
    /// </summary>
    public static string BuildHeroSupportText(AgentStatusSnapshot? status, bool isConnected, GuardianSettings settings)
    {
        if (!isConnected || status is null)
        {
            return "Agent is not responding — status may be stale.";
        }

        if (status.StateIsFault())
        {
            return BuildFaultShortDescription(status);
        }

        if (!status.GuardianEnabled)
        {
            return status.LastVerifiedMode is ChargingMode.Normal or ChargingMode.Rapid
                ? $"Mode {status.LastVerifiedMode.Value.DisplayName()} stays active — target is not enforced."
                : "Observation only — ChargePilot will make zero Lenovo mode writes.";
        }

        if (status.GuardianState == GuardianState.TelemetryUnknown)
        {
            return "Battery telemetry unavailable — automatic control paused safely.";
        }

        if (IsTargetProtectionContext(status))
        {
            if (status.LastVerifiedMode != ChargingMode.Conservation)
            {
                return "Target reached, awaiting direct Conservation verification.";
            }

            return status.ChargingState switch
            {
                BatteryChargingState.NotCharging when IsAboveTarget(status) =>
                    $"Conservation verified · {status.BatteryPercentage!.Value - status.TargetPercentage!.Value}% above target (no discharge taken).",
                BatteryChargingState.NotCharging => "Conservation verified · battery is resting at target.",
                BatteryChargingState.Charging => "Conservation verified · waiting for charge current to stop.",
                _ => "Conservation verified · electrical charging state unknown.",
            };
        }

        if (status.GuardianState is GuardianState.BoostingRapid or GuardianState.PreparingRapidBoost)
        {
            return "Rapid mode verified · boosting toward your configured target.";
        }

        if (status.GuardianState is GuardianState.BoostingStandard or GuardianState.PreparingStandardBoost)
        {
            return "Normal mode verified · boosting toward your configured target.";
        }

        if (status.AcState == AcPowerState.Disconnected)
        {
            string modeName = status.LastVerifiedMode?.DisplayName() ?? "Unverified mode";
            return $"Running on battery · {modeName} verified.";
        }

        if (IsAboveTarget(status))
        {
            return $"{status.BatteryPercentage!.Value - status.TargetPercentage!.Value}% above target · no discharge action is taken.";
        }

        if (status.BatteryPercentage is int pct && pct < settings.BoostStartPercentage)
        {
            return $"Below {settings.BoostStartPercentage}% boost start · Conservation verified.";
        }

        return $"Monitoring on AC · target {FormatPercent(status.TargetPercentage)}.";
    }

    /// <summary>
    /// Action/next-transition line rendered in the Smart Charge Rail footer.
    /// Complements BuildHeroSupportText() without repeating it word-for-word.
    /// </summary>
    public static string BuildRailFooterText(AgentStatusSnapshot? status, bool isConnected, GuardianSettings settings)
    {
        if (!isConnected || status is null)
        {
            return "Waiting for Agent connection.";
        }

        if (status.StateIsFault())
        {
            return status.CanClearFault
                ? "Automatic retries paused · use Retry recovery or Diagnostics."
                : "Open Diagnostics to inspect verified Agent evidence.";
        }

        if (status.GuardianState == GuardianState.TelemetryUnknown)
        {
            return "Waiting for valid Windows battery telemetry.";
        }

        if (!status.GuardianEnabled)
        {
            return $"Configured target {FormatPercent(status.TargetPercentage)} is paused (observation only).";
        }

        int? resume = status.ResumeBelowPercentage ?? status.ResumeTrigger;
        if (IsTargetProtectionContext(status))
        {
            if (status.LastVerifiedMode != ChargingMode.Conservation)
            {
                return "Awaiting verified Conservation mode.";
            }

            if (status.ChargingState == BatteryChargingState.Charging)
            {
                return $"Securing at {FormatPercent(status.SecureTrigger)} · Conservation active.";
            }

            return resume is int r
                ? $"Next: boost resumes when battery drops to {LessThanOrEqual}{r}%."
                : "Target hold active in Conservation mode.";
        }

        if (status.GuardianState is GuardianState.BoostingStandard or GuardianState.BoostingRapid)
        {
            string eta = FormatDurationShort(status.Telemetry?.EstimatedTimeToTargetSeconds);
            string etaSuffix = string.IsNullOrEmpty(eta) ? string.Empty : $"{Separator}~{eta} to {FormatPercent(status.TargetPercentage)}";
            return $"Securing Conservation at {FormatPercent(status.SecureTrigger)}{etaSuffix}.";
        }

        if (status.AcState == AcPowerState.Disconnected)
        {
            return status.TargetHoldActive && resume is int r
                ? $"Hold preserved · resumes on AC at {LessThanOrEqual}{r}%."
                : $"On AC: secures at {FormatPercent(status.SecureTrigger)}, target {FormatPercent(status.TargetPercentage)}.";
        }

        if (status.BatteryPercentage is int pct && pct < settings.BoostStartPercentage)
        {
            return $"Boost unlocks at {settings.BoostStartPercentage}% · secures at {FormatPercent(status.SecureTrigger)}.";
        }

        return $"Secures at {FormatPercent(status.SecureTrigger)} · resumes {LessThanOrEqual}{FormatPercent(resume)}.";
    }

    public static string BuildHeroTelemetryText(AgentStatusSnapshot? status)
    {
        BatteryTelemetry? telemetry = status?.Telemetry;
        if (telemetry is null)
        {
            return string.Empty;
        }

        var parts = new List<string>(2);
        if (telemetry.ChargeRateMilliwatts is int rateMw && rateMw != 0)
        {
            double watts = rateMw / 1000.0;
            string sign = watts > 0 ? "+" : "\u2212";
            parts.Add(string.Format(CultureInfo.InvariantCulture, "{0}{1:0.0} W", sign, Math.Abs(watts)));
        }

        if (status?.AcState == AcPowerState.Connected
            && status.ChargingState == BatteryChargingState.Charging
            && telemetry.EstimatedTimeToTargetSeconds is int toTargetSec
            && toTargetSec > 0
            && status.TargetPercentage is int target)
        {
            parts.Add($"~{FormatDurationShort(toTargetSec)} to {target}%");
        }
        else if (status?.AcState == AcPowerState.Disconnected
                 && telemetry.EstimatedTimeRemainingSeconds is int remainingSec
                 && remainingSec > 0)
        {
            parts.Add($"~{FormatDurationShort(remainingSec)} left");
        }

        return string.Join(Separator, parts);
    }

    public static string BuildPowerRateDetail(AgentStatusSnapshot? status)
    {
        string charging = status?.ChargingState switch
        {
            BatteryChargingState.Charging => "Charging",
            BatteryChargingState.NotCharging => "Not charging",
            _ => "Charging unknown",
        };

        if (status?.Telemetry?.ChargeRateMilliwatts is int rateMw && rateMw != 0)
        {
            double watts = rateMw / 1000.0;
            string sign = watts > 0 ? "+" : "\u2212";
            return string.Format(CultureInfo.InvariantCulture, "{0}{1}{2}{3:0.0} W", charging, Separator, sign, Math.Abs(watts));
        }

        return charging;
    }

    public static (string Label, string Value, string Subtext) BuildThirdFactCard(AgentStatusSnapshot? status)
    {
        BatteryTelemetry? telemetry = status?.Telemetry;
        if (telemetry?.BatteryHealthPercentage is double health && health > 0)
        {
            string healthValue = string.Format(CultureInfo.InvariantCulture, "{0:0.#}%", health);
            if (telemetry.CycleCount is int cycles && cycles >= 0)
            {
                healthValue = string.Format(CultureInfo.InvariantCulture, "{0:0.#}%{1}{2} cycles", health, Separator, cycles);
            }

            string subtext;
            if (telemetry.FullChargeCapacityMilliwattHours is int fullMwh
                && telemetry.DesignCapacityMilliwattHours is int designMwh
                && fullMwh > 0
                && designMwh > 0)
            {
                subtext = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:0.0} / {1:0.0} Wh",
                    fullMwh / 1000.0,
                    designMwh / 1000.0);
                if (telemetry.TemperatureCelsius is double temp)
                {
                    subtext += string.Format(CultureInfo.InvariantCulture, "{0}{1:0.0}\u00B0C", Separator, temp);
                }
            }
            else if (telemetry.TemperatureCelsius is double tempOnly)
            {
                subtext = string.Format(CultureInfo.InvariantCulture, "{0:0.0}\u00B0C", tempOnly);
            }
            else
            {
                subtext = BuildTargetContextText(status);
            }

            return ("Battery health", healthValue, subtext);
        }

        string targetValue = status?.TargetPercentage is int t ? $"Target {t}%" : "Target " + EmDash;
        return ("Charge plan", targetValue, BuildTargetContextText(status));
    }

    public static string BuildTargetContextText(AgentStatusSnapshot? status)
    {
        if (status?.TargetPercentage is not int target)
        {
            return "Target unavailable";
        }

        if (status.TargetHoldActive)
        {
            return $"Resume {LessThanOrEqual}{FormatPercent(status.ResumeBelowPercentage ?? status.ResumeTrigger)}";
        }

        return $"Secure {FormatPercent(status.SecureTrigger)}{Separator}target {target}%";
    }

    public static string BuildFaultShortDescription(AgentStatusSnapshot? status) =>
        !string.IsNullOrWhiteSpace(status?.RuntimeJournalWarning)
            ? status.RuntimeJournalWarning!
            : status?.GuardianState switch
            {
                GuardianState.ModeVerificationFailed => "The Agent could not verify the requested Lenovo mode. Automatic retries are paused.",
                GuardianState.ProtectionRestoreFailed => "Conservation could not be directly verified. Keep the laptop under observation.",
                GuardianState.BackendUnavailable => "The Lenovo backend is unavailable; automatic control is paused.",
                GuardianState.SleepInhibitionFailed => status.SleepInhibitionError ?? "Could not acquire Windows sleep lock; boost paused safely.",
                _ => "The Agent reported a protection fault.",
            };

    public static string BuildFaultHeadline(AgentStatusSnapshot? status) => status?.GuardianState switch
    {
        GuardianState.ModeVerificationFailed => "Mode verification failed",
        GuardianState.ProtectionRestoreFailed => "Protection could not be verified",
        GuardianState.BackendUnavailable => "Backend unavailable",
        GuardianState.SleepInhibitionFailed => "Sleep lock unavailable",
        GuardianState.TelemetryUnknown => "Telemetry unavailable",
        _ when !string.IsNullOrWhiteSpace(status?.RuntimeJournalWarning) => "Runtime journal needs review",
        _ => "Attention required",
    };

    public static string FormatPercent(int? value) =>
        value is int pct ? string.Format(CultureInfo.InvariantCulture, "{0}%", pct) : EmDash;

    public static string FormatAge(DateTimeOffset timestamp)
    {
        TimeSpan age = DateTimeOffset.UtcNow - timestamp.ToUniversalTime();
        if (age < TimeSpan.FromSeconds(1))
        {
            return "just now";
        }

        return age.TotalSeconds < 60
            ? string.Format(CultureInfo.InvariantCulture, "{0}s ago", (int)age.TotalSeconds)
            : age.TotalMinutes < 60
                ? string.Format(CultureInfo.InvariantCulture, "{0}m ago", (int)age.TotalMinutes)
                : string.Format(CultureInfo.InvariantCulture, "{0}h ago", (int)age.TotalHours);
    }

    public static string FormatDurationShort(int? totalSeconds)
    {
        if (totalSeconds is not int seconds || seconds <= 0)
        {
            return string.Empty;
        }

        int totalMinutes = Math.Max(1, (int)Math.Round(seconds / 60.0, MidpointRounding.AwayFromZero));
        int hours = totalMinutes / 60;
        int minutes = totalMinutes % 60;
        if (hours <= 0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}m", minutes);
        }

        return minutes == 0
            ? string.Format(CultureInfo.InvariantCulture, "{0}h", hours)
            : string.Format(CultureInfo.InvariantCulture, "{0}h {1}m", hours, minutes);
    }

    public static string SplitWords(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length + 8);
        foreach (char character in value)
        {
            if (char.IsUpper(character) && builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(character);
        }

        return builder.ToString();
    }
}
