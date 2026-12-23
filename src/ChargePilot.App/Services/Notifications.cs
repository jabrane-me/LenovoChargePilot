using System.ComponentModel;
using System.Runtime.CompilerServices;
using ChargePilot.Core;

namespace ChargePilot.App;

public sealed class NotificationDeduplicator
{
    private readonly Dictionary<string, DateTimeOffset> lastShown = new(StringComparer.Ordinal);

    public bool TryAccept(NotificationContent content, DateTimeOffset now, TimeSpan cooldown)
    {
        string identity = content.DeduplicationKey ?? content.Kind.ToString();
        if (lastShown.TryGetValue(identity, out DateTimeOffset previous)
            && now - previous < cooldown)
        {
            return false;
        }

        lastShown[identity] = now;
        if (lastShown.Count > 48)
        {
            foreach (string staleKey in lastShown
                         .Where(entry => now - entry.Value > TimeSpan.FromHours(2))
                         .Select(entry => entry.Key)
                         .ToArray())
            {
                lastShown.Remove(staleKey);
            }
        }

        return true;
    }
}

/// <summary>
/// App-only presentation policy for Windows toast notifications. The Agent and
/// Guardian never consult this policy; disabling a toast only changes presentation.
/// </summary>
public sealed class NotificationPolicy
{
    private readonly NotificationDeduplicator deduplicator = new();
    private bool startupToastShown;

    public bool TryAccept(
        NotificationContent content,
        UiPreferences preferences,
        bool startupContext,
        bool initialConnection,
        DateTimeOffset now)
    {
        bool isStartupToast = content.Kind == NotificationKind.AppStarted;
        if (isStartupToast)
        {
            if (startupToastShown)
            {
                return false;
            }

            startupToastShown = true;
        }

        if (!preferences.NotificationsEnabled
            || !NotificationPreferenceDefaults.IsEnabled(preferences, content.Kind))
        {
            return false;
        }

        // Silent startup suppresses routine startup notices only; warnings, faults,
        // and reconnects after a real disconnect are never suppressed by SilentStartup.
        if (preferences.SilentStartup
            && startupContext
            && (isStartupToast || (content.Kind == NotificationKind.AgentConnected && initialConnection)))
        {
            return false;
        }

        TimeSpan cooldown = content.Severity == NotificationSeverity.Informational
            ? TimeSpan.FromMinutes(15)
            : TimeSpan.FromMinutes(5);
        return deduplicator.TryAccept(content, now, cooldown);
    }
}

public static class NotificationPreferenceDefaults
{
    public static UiPreferences RestoreRecommended(UiPreferences current) => current with
    {
        NotificationsEnabled = true,
        AppStartedNotification = false,
        AgentConnectedNotification = false,
        AgentDisconnectedNotification = true,
        AgentReconnectedNotification = false,
        StartupRepairRequiredNotification = true,
        StandardBoostStartedNotification = true,
        RapidBoostStartedNotification = true,
        SecureTriggerReachedNotification = false,
        TargetSecuredNotification = true,
        RechargeSessionResumedNotification = true,
        AcDisconnectedDuringSessionNotification = false,
        AcReconnectedDuringSessionNotification = false,
        GuardianEnabledNotification = false,
        AutomaticControlPausedNotification = true,
        ChargePlanChangedNotification = false,
        ModeVerificationFailedNotification = true,
        ConservationRestorationFailedNotification = true,
        BackendUnavailableNotification = true,
        BatteryTelemetryUnavailableNotification = true,
        StartupTaskUnhealthyNotification = true,
        GuardianCannotEnforceTargetNotification = true,
    };

    public static bool IsEnabled(UiPreferences preferences, NotificationKind kind) => kind switch
    {
        NotificationKind.AppStarted => preferences.AppStartedNotification,
        NotificationKind.ProtectedAtTarget => preferences.TargetSecuredNotification,
        NotificationKind.TargetSecuring => preferences.SecureTriggerReachedNotification,
        NotificationKind.StandardBoostStarted => preferences.StandardBoostStartedNotification,
        NotificationKind.RapidBoostStarted => preferences.RapidBoostStartedNotification,
        NotificationKind.RechargeSessionResumed => preferences.RechargeSessionResumedNotification,
        NotificationKind.GuardianEnabled => preferences.GuardianEnabledNotification,
        NotificationKind.AutomaticControlPaused => preferences.AutomaticControlPausedNotification,
        NotificationKind.ChargePlanChanged => preferences.ChargePlanChangedNotification,
        NotificationKind.StartupNeedsAttention => preferences.StartupRepairRequiredNotification,
        NotificationKind.StartupTaskUnhealthy => preferences.StartupTaskUnhealthyNotification,
        NotificationKind.ModeVerificationFailed => preferences.ModeVerificationFailedNotification,
        NotificationKind.ProtectionRestorationFailed => preferences.ConservationRestorationFailedNotification,
        NotificationKind.BackendUnavailable => preferences.BackendUnavailableNotification,
        NotificationKind.BatteryTelemetryUnavailable => preferences.BatteryTelemetryUnavailableNotification,
        NotificationKind.GuardianCannotEnforceTarget => preferences.GuardianCannotEnforceTargetNotification,
        NotificationKind.ChargerDisconnected => preferences.AcDisconnectedDuringSessionNotification,
        NotificationKind.ChargerReconnected => preferences.AcReconnectedDuringSessionNotification,
        NotificationKind.AgentUnavailable => preferences.AgentDisconnectedNotification,
        NotificationKind.AgentConnected => preferences.AgentConnectedNotification,
        NotificationKind.AgentReconnected => preferences.AgentReconnectedNotification,
        _ => false,
    };
}

/// <summary>
/// Editable App-local notification preferences used by Settings with full
/// INotifyPropertyChanged so disabling NotificationsEnabled immediately dims
/// child toggles and updates Settings dirty tracking.
/// </summary>
public sealed class NotificationPreferencesEditor : INotifyPropertyChanged
{
    private bool notificationsEnabled;
    private bool appStarted;
    private bool agentConnected;
    private bool agentDisconnected;
    private bool agentReconnected;
    private bool startupRepairRequired;
    private bool standardBoostStarted;
    private bool rapidBoostStarted;
    private bool secureTriggerReached;
    private bool targetSecured;
    private bool rechargeSessionResumed;
    private bool acDisconnectedDuringSession;
    private bool acReconnectedDuringSession;
    private bool guardianEnabled;
    private bool automaticControlPaused;
    private bool chargePlanChanged;
    private bool modeVerificationFailed;
    private bool conservationRestorationFailed;
    private bool backendUnavailable;
    private bool batteryTelemetryUnavailable;
    private bool startupTaskUnhealthy;
    private bool guardianCannotEnforceTarget;

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool NotificationsEnabled { get => notificationsEnabled; set => Set(ref notificationsEnabled, value); }
    public bool AppStarted { get => appStarted; set => Set(ref appStarted, value); }
    public bool AgentConnected { get => agentConnected; set => Set(ref agentConnected, value); }
    public bool AgentDisconnected { get => agentDisconnected; set => Set(ref agentDisconnected, value); }
    public bool AgentReconnected { get => agentReconnected; set => Set(ref agentReconnected, value); }
    public bool StartupRepairRequired { get => startupRepairRequired; set => Set(ref startupRepairRequired, value); }
    public bool StandardBoostStarted { get => standardBoostStarted; set => Set(ref standardBoostStarted, value); }
    public bool RapidBoostStarted { get => rapidBoostStarted; set => Set(ref rapidBoostStarted, value); }
    public bool SecureTriggerReached { get => secureTriggerReached; set => Set(ref secureTriggerReached, value); }
    public bool TargetSecured { get => targetSecured; set => Set(ref targetSecured, value); }
    public bool RechargeSessionResumed { get => rechargeSessionResumed; set => Set(ref rechargeSessionResumed, value); }
    public bool AcDisconnectedDuringSession { get => acDisconnectedDuringSession; set => Set(ref acDisconnectedDuringSession, value); }
    public bool AcReconnectedDuringSession { get => acReconnectedDuringSession; set => Set(ref acReconnectedDuringSession, value); }
    public bool GuardianEnabled { get => guardianEnabled; set => Set(ref guardianEnabled, value); }
    public bool AutomaticControlPaused { get => automaticControlPaused; set => Set(ref automaticControlPaused, value); }
    public bool ChargePlanChanged { get => chargePlanChanged; set => Set(ref chargePlanChanged, value); }
    public bool ModeVerificationFailed { get => modeVerificationFailed; set => Set(ref modeVerificationFailed, value); }
    public bool ConservationRestorationFailed { get => conservationRestorationFailed; set => Set(ref conservationRestorationFailed, value); }
    public bool BackendUnavailable { get => backendUnavailable; set => Set(ref backendUnavailable, value); }
    public bool BatteryTelemetryUnavailable { get => batteryTelemetryUnavailable; set => Set(ref batteryTelemetryUnavailable, value); }
    public bool StartupTaskUnhealthy { get => startupTaskUnhealthy; set => Set(ref startupTaskUnhealthy, value); }
    public bool GuardianCannotEnforceTarget { get => guardianCannotEnforceTarget; set => Set(ref guardianCannotEnforceTarget, value); }

    public static NotificationPreferencesEditor From(UiPreferences preferences) => new()
    {
        notificationsEnabled = preferences.NotificationsEnabled,
        appStarted = preferences.AppStartedNotification,
        agentConnected = preferences.AgentConnectedNotification,
        agentDisconnected = preferences.AgentDisconnectedNotification,
        agentReconnected = preferences.AgentReconnectedNotification,
        startupRepairRequired = preferences.StartupRepairRequiredNotification,
        standardBoostStarted = preferences.StandardBoostStartedNotification,
        rapidBoostStarted = preferences.RapidBoostStartedNotification,
        secureTriggerReached = preferences.SecureTriggerReachedNotification,
        targetSecured = preferences.TargetSecuredNotification,
        rechargeSessionResumed = preferences.RechargeSessionResumedNotification,
        acDisconnectedDuringSession = preferences.AcDisconnectedDuringSessionNotification,
        acReconnectedDuringSession = preferences.AcReconnectedDuringSessionNotification,
        guardianEnabled = preferences.GuardianEnabledNotification,
        automaticControlPaused = preferences.AutomaticControlPausedNotification,
        chargePlanChanged = preferences.ChargePlanChangedNotification,
        modeVerificationFailed = preferences.ModeVerificationFailedNotification,
        conservationRestorationFailed = preferences.ConservationRestorationFailedNotification,
        backendUnavailable = preferences.BackendUnavailableNotification,
        batteryTelemetryUnavailable = preferences.BatteryTelemetryUnavailableNotification,
        startupTaskUnhealthy = preferences.StartupTaskUnhealthyNotification,
        guardianCannotEnforceTarget = preferences.GuardianCannotEnforceTargetNotification,
    };

    public bool HasChanges(UiPreferences preferences) =>
        ToPreferences(preferences) != preferences;

    public UiPreferences ToPreferences(UiPreferences current) => current with
    {
        NotificationsEnabled = NotificationsEnabled,
        AppStartedNotification = AppStarted,
        AgentConnectedNotification = AgentConnected,
        AgentDisconnectedNotification = AgentDisconnected,
        AgentReconnectedNotification = AgentReconnected,
        StartupRepairRequiredNotification = StartupRepairRequired,
        StandardBoostStartedNotification = StandardBoostStarted,
        RapidBoostStartedNotification = RapidBoostStarted,
        SecureTriggerReachedNotification = SecureTriggerReached,
        TargetSecuredNotification = TargetSecured,
        RechargeSessionResumedNotification = RechargeSessionResumed,
        AcDisconnectedDuringSessionNotification = AcDisconnectedDuringSession,
        AcReconnectedDuringSessionNotification = AcReconnectedDuringSession,
        GuardianEnabledNotification = GuardianEnabled,
        AutomaticControlPausedNotification = AutomaticControlPaused,
        ChargePlanChangedNotification = ChargePlanChanged,
        ModeVerificationFailedNotification = ModeVerificationFailed,
        ConservationRestorationFailedNotification = ConservationRestorationFailed,
        BackendUnavailableNotification = BackendUnavailable,
        BatteryTelemetryUnavailableNotification = BatteryTelemetryUnavailable,
        StartupTaskUnhealthyNotification = StartupTaskUnhealthy,
        GuardianCannotEnforceTargetNotification = GuardianCannotEnforceTarget,
    };

    public void EnableAll() => SetAll(true);

    public void DisableAll() => SetAll(false);

    public void RestoreRecommendedDefaults(UiPreferences current)
    {
        CopyFrom(From(NotificationPreferenceDefaults.RestoreRecommended(current)));
        NotifyAll();
    }

    private void SetAll(bool enabled)
    {
        notificationsEnabled = enabled;
        appStarted = enabled;
        agentConnected = enabled;
        agentDisconnected = enabled;
        agentReconnected = enabled;
        startupRepairRequired = enabled;
        standardBoostStarted = enabled;
        rapidBoostStarted = enabled;
        secureTriggerReached = enabled;
        targetSecured = enabled;
        rechargeSessionResumed = enabled;
        acDisconnectedDuringSession = enabled;
        acReconnectedDuringSession = enabled;
        guardianEnabled = enabled;
        automaticControlPaused = enabled;
        chargePlanChanged = enabled;
        modeVerificationFailed = enabled;
        conservationRestorationFailed = enabled;
        backendUnavailable = enabled;
        batteryTelemetryUnavailable = enabled;
        startupTaskUnhealthy = enabled;
        guardianCannotEnforceTarget = enabled;
        NotifyAll();
    }

    private void CopyFrom(NotificationPreferencesEditor other)
    {
        notificationsEnabled = other.notificationsEnabled;
        appStarted = other.appStarted;
        agentConnected = other.agentConnected;
        agentDisconnected = other.agentDisconnected;
        agentReconnected = other.agentReconnected;
        startupRepairRequired = other.startupRepairRequired;
        standardBoostStarted = other.standardBoostStarted;
        rapidBoostStarted = other.rapidBoostStarted;
        secureTriggerReached = other.secureTriggerReached;
        targetSecured = other.targetSecured;
        rechargeSessionResumed = other.rechargeSessionResumed;
        acDisconnectedDuringSession = other.acDisconnectedDuringSession;
        acReconnectedDuringSession = other.acReconnectedDuringSession;
        guardianEnabled = other.guardianEnabled;
        automaticControlPaused = other.automaticControlPaused;
        chargePlanChanged = other.chargePlanChanged;
        modeVerificationFailed = other.modeVerificationFailed;
        conservationRestorationFailed = other.conservationRestorationFailed;
        backendUnavailable = other.backendUnavailable;
        batteryTelemetryUnavailable = other.batteryTelemetryUnavailable;
        startupTaskUnhealthy = other.startupTaskUnhealthy;
        guardianCannotEnforceTarget = other.guardianCannotEnforceTarget;
    }

    private void Set(ref bool field, bool value, [CallerMemberName] string? propertyName = null)
    {
        if (field == value)
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private void NotifyAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

public static class NotificationCatalog
{
    private const string Separator = StatusFormatter.Separator;
    private const string LessThanOrEqual = StatusFormatter.LessThanOrEqual;

    public static NotificationContent? Build(AgentStatusSnapshot? previous, AgentStatusSnapshot current)
    {
        if (current.GuardianState == GuardianState.BackendUnavailable)
        {
            return new(
                NotificationKind.BackendUnavailable,
                "Backend unavailable",
                $"{Battery(current)}{Separator}Lenovo mode control is unavailable",
                NotificationSeverity.Error,
                "Open diagnostics");
        }

        if (current.GuardianState == GuardianState.TelemetryUnknown
            && (previous is null || previous.GuardianState != GuardianState.TelemetryUnknown))
        {
            return new(
                NotificationKind.BatteryTelemetryUnavailable,
                "Battery telemetry unavailable",
                "Protection paused until valid telemetry returns",
                NotificationSeverity.Error,
                "Open diagnostics");
        }

        if (current.HighChargeDangerActive
            && (previous is null || !previous.HighChargeDangerActive))
        {
            return new(
                NotificationKind.GuardianCannotEnforceTarget,
                "High charge danger alert",
                $"{Battery(current)}{Separator}Target {StatusFormatter.FormatPercent(current.TargetPercentage)} exceeded while boost active",
                NotificationSeverity.Error,
                "Open diagnostics");
        }

        if (current.ChargePlateauDetected
            && (previous is null || !previous.ChargePlateauDetected))
        {
            return new(
                NotificationKind.GuardianCannotEnforceTarget,
                "Charge plateau detected",
                current.ChargePlateauDetail ?? $"{Battery(current)}{Separator}Battery stopped rising during boost",
                NotificationSeverity.Warning,
                "Open diagnostics");
        }

        if (current.StateIsFault())
        {
            return current.GuardianState switch
            {
                GuardianState.ModeVerificationFailed => new(
                    NotificationKind.ModeVerificationFailed,
                    "Mode verification failed",
                    $"{Battery(current)}{Separator}Lenovo mode not verified",
                    NotificationSeverity.Error,
                    "Open diagnostics"),
                GuardianState.SleepInhibitionFailed => new(
                    NotificationKind.GuardianCannotEnforceTarget,
                    "Sleep lock unavailable",
                    $"{Battery(current)}{Separator}Boost paused safely",
                    NotificationSeverity.Error,
                    "Open diagnostics"),
                _ => new(
                    NotificationKind.ProtectionRestorationFailed,
                    "Protection restoration failed",
                    $"{Battery(current)}{Separator}Conservation not verified",
                    NotificationSeverity.Error,
                    "Open diagnostics"),
            };
        }

        if (current.Settings?.StartWithWindows == true
            && !current.StartupHealth.IsHealthy
            && (previous is null || previous.StartupHealth.IsHealthy))
        {
            bool taskMissing = current.StartupHealth.Detail.Contains("missing", StringComparison.OrdinalIgnoreCase);
            return new(
                taskMissing ? NotificationKind.StartupNeedsAttention : NotificationKind.StartupTaskUnhealthy,
                taskMissing ? "Startup repair required" : "Startup task unhealthy",
                $"Start with Windows on{Separator}{(taskMissing ? "Task missing" : "Task unhealthy")}",
                NotificationSeverity.Warning,
                "Fix");
        }

        if (previous is null)
        {
            return null;
        }

        if (!previous.GuardianEnabled && current.GuardianEnabled)
        {
            return new(
                NotificationKind.GuardianEnabled,
                "Guardian enabled",
                $"{Battery(current)}{Separator}Target {StatusFormatter.FormatPercent(current.TargetPercentage)}",
                NotificationSeverity.Informational,
                "Open");
        }

        if (previous.GuardianEnabled && !current.GuardianEnabled && current.LastVerifiedMode is ChargingMode.Normal or ChargingMode.Rapid)
        {
            return new(
                NotificationKind.AutomaticControlPaused,
                "Guardian paused",
                $"{Battery(current)}{Separator}Mode {current.LastVerifiedMode!.Value.DisplayName()}{Separator}Target not enforced",
                NotificationSeverity.Warning,
                "Resume");
        }

        if (previous.TargetHoldActive
            && current.GuardianState is GuardianState.BoostingStandard or GuardianState.BoostingRapid)
        {
            string modeLabel = current.GuardianState == GuardianState.BoostingRapid ? "Rapid" : "Standard";
            return new(
                NotificationKind.RechargeSessionResumed,
                "Recharge session resumed",
                $"{Battery(current)}{Separator}{modeLabel} boost to {StatusFormatter.FormatPercent(current.TargetPercentage)}",
                NotificationSeverity.Informational,
                "Open",
                SessionKey(current, "resumed"));
        }

        if (previous.GuardianState != GuardianState.BoostingStandard && current.GuardianState == GuardianState.BoostingStandard)
        {
            return new(
                NotificationKind.StandardBoostStarted,
                "Standard boost started",
                $"{Battery(current)}{Separator}Target {StatusFormatter.FormatPercent(current.TargetPercentage)}{Separator}Mode Normal",
                NotificationSeverity.Informational,
                "Open",
                SessionKey(current, "standard"));
        }

        if (previous.GuardianState != GuardianState.BoostingRapid && current.GuardianState == GuardianState.BoostingRapid)
        {
            return new(
                NotificationKind.RapidBoostStarted,
                "Rapid boost started",
                $"{Battery(current)}{Separator}Target {StatusFormatter.FormatPercent(current.TargetPercentage)}{Separator}Mode Rapid",
                NotificationSeverity.Informational,
                "Open",
                SessionKey(current, "rapid"));
        }

        if (!previous.TargetHoldActive && current.TargetHoldActive)
        {
            return TargetProtectionStatus(current);
        }

        if (current.TargetHoldActive
            && (previous.ChargingState != current.ChargingState || previous.LastVerifiedMode != current.LastVerifiedMode))
        {
            return TargetProtectionStatus(current);
        }

        if (previous.AcState == AcPowerState.Connected && current.AcState == AcPowerState.Disconnected && previous.ProtectionReduced)
        {
            return current.LastVerifiedMode == ChargingMode.Conservation
                ? new(NotificationKind.ChargerDisconnected, "Charger disconnected", $"{Battery(current)}{Separator}Conservation verified", NotificationSeverity.Informational)
                : new(NotificationKind.ProtectionRestorationFailed, "Protection could not be verified", $"{Battery(current)}{Separator}Guardian needs attention", NotificationSeverity.Error, "Open diagnostics");
        }

        if (previous.AcState == AcPowerState.Disconnected && current.AcState == AcPowerState.Connected && current.GuardianEnabled)
        {
            return new(
                NotificationKind.ChargerReconnected,
                "Charger reconnected",
                $"{Battery(current)}{Separator}Target {StatusFormatter.FormatPercent(current.TargetPercentage)}",
                NotificationSeverity.Informational);
        }

        if (ChargePlanChanged(previous, current))
        {
            return new(
                NotificationKind.ChargePlanChanged,
                "Charge plan updated",
                $"Target {StatusFormatter.FormatPercent(current.TargetPercentage)}{Separator}Secure {StatusFormatter.FormatPercent(current.SecureTrigger)}",
                NotificationSeverity.Informational,
                null,
                $"plan:{current.SettingsRevision}");
        }

        return null;
    }

    private static bool ChargePlanChanged(AgentStatusSnapshot previous, AgentStatusSnapshot current) =>
        previous.SettingsRevision != current.SettingsRevision
        && (previous.TargetPercentage != current.TargetPercentage
            || previous.SecureTrigger != current.SecureTrigger
            || previous.ResumeTrigger != current.ResumeTrigger
            || previous.Settings?.RapidBoostEnabled != current.Settings?.RapidBoostEnabled);

    private static NotificationContent TargetProtectionStatus(AgentStatusSnapshot status)
    {
        string session = string.IsNullOrWhiteSpace(status.CurrentSessionIdentifier)
            ? "unknown"
            : status.CurrentSessionIdentifier;
        string completed = status.CompletedAtUtc?.UtcDateTime.Ticks.ToString() ?? "pending";
        string deduplicationKey = $"target:{session}:{completed}";

        if (status.LastVerifiedMode != ChargingMode.Conservation)
        {
            return new(
                NotificationKind.ModeVerificationFailed,
                "Mode verification failed",
                $"{Battery(status)}{Separator}Conservation not verified",
                NotificationSeverity.Error,
                "Open diagnostics",
                deduplicationKey);
        }

        string hold = $"Resume {LessThanOrEqual}{StatusFormatter.FormatPercent(status.ResumeBelowPercentage ?? status.ResumeTrigger)}";
        return status.ChargingState switch
        {
            BatteryChargingState.NotCharging when StatusFormatter.IsAboveTarget(status) =>
                new(NotificationKind.ProtectedAtTarget, "Protected above target", $"{Battery(status)}{Separator}Conservation verified{Separator}{hold}", NotificationSeverity.Informational, null, deduplicationKey),
            BatteryChargingState.NotCharging =>
                new(NotificationKind.ProtectedAtTarget, "Protected at target", $"{Battery(status)}{Separator}Conservation verified{Separator}{hold}", NotificationSeverity.Informational, null, deduplicationKey),
            BatteryChargingState.Charging =>
                new(NotificationKind.TargetSecuring, "Securing target", $"{Battery(status)}{Separator}Conservation verified{Separator}Still charging", NotificationSeverity.Warning, null, deduplicationKey),
            _ =>
                new(NotificationKind.TargetSecuring, "Conservation verified", $"{Battery(status)}{Separator}Charging state unknown{Separator}{hold}", NotificationSeverity.Informational, null, deduplicationKey),
        };
    }

    private static string Battery(AgentStatusSnapshot status) =>
        status.BatteryPercentage is int battery ? $"{battery}%" : "Battery unavailable";

    private static string SessionKey(AgentStatusSnapshot status, string eventName) =>
        string.IsNullOrWhiteSpace(status.CurrentSessionIdentifier)
            ? $"{eventName}:{status.GuardianState}"
            : $"{eventName}:{status.CurrentSessionIdentifier}";
}
