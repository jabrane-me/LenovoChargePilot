using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChargePilot.Client;
using ChargePilot.Core;

namespace ChargePilot.App;

public sealed record InlineConfirmationState(
    string Title,
    string Detail,
    string ConfirmLabel,
    SemanticTone Tone,
    Func<Task> ConfirmAction);

public sealed class MainViewModel : ObservableObject
{
    private static readonly JsonSerializerOptions StatusJsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly int[] DefaultQuickTargets = { 70, 75, 80, 85, 90 };

    private readonly ChargePilotAgentClient client;
    private readonly UiPreferencesStore preferencesStore;
    private readonly bool preview;
    private UiPreferences preferences;
    private GuardianSettings fallbackSettings = GuardianSettings.Defaults;
    private AgentStatusSnapshot? status;
    private bool connectionAvailable;
    private bool isRefreshing;
    private bool isBusy;
    private string? busyMessage;
    private string? lastError;
    private string? actionFeedback;
    private DateTimeOffset? lastSuccessfulRefreshUtc;
    private InlineConfirmationState? pendingConfirmation;
    private bool isQuickTargetOpen;
    private string? cachedStatusJson;
    private AgentStatusSnapshot? cachedStatusJsonSnapshot;

    public MainViewModel(
        ChargePilotAgentClient client,
        UiPreferencesStore preferencesStore,
        AgentStatusSnapshot? previewStatus = null,
        bool previewMode = false,
        UiPreferences? initialPreferences = null)
    {
        this.client = client;
        this.preferencesStore = preferencesStore;
        preferences = initialPreferences ?? preferencesStore.Load();
        preview = previewMode || previewStatus is not null;
        status = previewStatus;
        connectionAvailable = previewStatus is not null;
        if (previewStatus?.Settings is not null)
        {
            fallbackSettings = previewStatus.Settings;
        }
    }

    public event EventHandler<AgentStatusSnapshot>? StatusChanged;
    public event EventHandler<bool>? ConnectionChanged;

    public ChargePilotAgentClient Client => client;
    public UiPreferencesStore PreferencesStore => preferencesStore;
    public AgentStatusSnapshot? Status => status;
    public bool IsPreview => preview;
    public bool IsConnected => connectionAvailable;
    public bool IsRefreshing => isRefreshing;
    public bool IsBusy => isBusy;
    public string? BusyMessage => busyMessage;
    public string? LastError => lastError;
    public string? ActionFeedback => actionFeedback;
    public bool HasActionFeedback => !string.IsNullOrWhiteSpace(actionFeedback);
    public UiPreferences Preferences => preferences;
    public ThemeMode Theme => preferences.Theme;
    public bool IsDarkTheme => ThemeManager.IsDark;
    public bool WidgetVisible => preferences.WidgetVisible;
    public bool WidgetPinned => preferences.WidgetPinned;
    public double? WidgetLeft => preferences.WidgetLeft;
    public double? WidgetTop => preferences.WidgetTop;
    public bool ReduceMotion => preferences.ReduceMotion;
    public bool SilentStartup => preferences.SilentStartup;
    public bool NotificationsEnabled => preferences.NotificationsEnabled;
    public bool OnboardingCompleted => preferences.OnboardingCompleted;
    public GuardianSettings Settings => status?.Settings ?? fallbackSettings;
    public bool IsGuardianOn => status?.GuardianEnabled == true;
    public bool IsRapidSelected => Settings.RapidBoostEnabled;
    public bool IsStandardSelected => !Settings.RapidBoostEnabled;
    public int[] QuickTargets => DefaultQuickTargets;

    public InlineConfirmationState? PendingConfirmation
    {
        get => pendingConfirmation;
        private set
        {
            if (SetProperty(ref pendingConfirmation, value))
            {
                OnPropertyChanged(nameof(HasPendingConfirmation));
            }
        }
    }

    public bool HasPendingConfirmation => pendingConfirmation is not null;

    public bool IsQuickTargetOpen
    {
        get => isQuickTargetOpen;
        set => SetProperty(ref isQuickTargetOpen, value);
    }

    public int BatteryPercentage => status?.BatteryPercentage ?? 0;
    public int? BatteryValue => status?.BatteryPercentage;
    public bool HasBatteryPercentage => status?.BatteryPercentage is not null;
    public string BatteryPercentageText => status?.BatteryPercentage is int percentage
        ? percentage.ToString(CultureInfo.InvariantCulture)
        : string.Empty;
    public string BatteryDisplay => StatusFormatter.FormatPercent(status?.BatteryPercentage);

    public string ConnectionText => IsConnected ? "Agent connected" : "Agent unavailable";
    public string ConnectionDetail => IsConnected
        ? lastSuccessfulRefreshUtc is DateTimeOffset refreshedUtc
            ? $"Latest status {StatusFormatter.FormatAge(refreshedUtc)}."
            : "The Agent is responding."
        : string.IsNullOrWhiteSpace(lastError)
            ? "No Agent status has been received yet."
            : $"No Agent status received. Last IPC error: {lastError}";

    public SemanticTone StateTone => StatusFormatter.ResolveStateTone(status, IsConnected);
    public StateIconKind StateIcon => StatusFormatter.ResolveStateIcon(status, IsConnected);
    public SemanticTone ModeTone => StatusFormatter.ResolveModeTone(status?.LastVerifiedMode, status?.StateIsFault() == true);
    public SemanticTone PowerTone => StatusFormatter.ResolvePowerTone(status?.AcState);
    public SemanticTone GuardianTone => StatusFormatter.ResolveGuardianTone(status, IsConnected);
    public SemanticTone StartupHealthTone => StatusFormatter.ResolveStartupTone(Settings, status);

    public ChargingMode? VerifiedMode => status?.LastVerifiedMode;
    public AcPowerState AcState => status?.AcState ?? AcPowerState.Unknown;

    public string GuardianTitle => StatusFormatter.BuildGuardianTitle(status, IsConnected);
    public string StateChipText => GuardianTitle;
    public string HeroSupportText => StatusFormatter.BuildHeroSupportText(status, IsConnected, Settings);
    public string HeroTelemetryText => StatusFormatter.BuildHeroTelemetryText(status);
    public bool HasHeroTelemetry => !string.IsNullOrWhiteSpace(HeroTelemetryText);
    public string RailStatusText => StatusFormatter.BuildRailFooterText(status, IsConnected, Settings);
    public string TargetContextText => StatusFormatter.BuildTargetContextText(status);
    public string TargetChipLabel => $"Target {StatusFormatter.FormatPercent(status?.TargetPercentage ?? Settings.TargetPercentage)}";
    public string GuardianStateLabel => !IsConnected ? "Offline" : IsGuardianOn ? "On" : "Paused";
    public string GuardianDescription => HeroSupportText;

    public string ModeSummaryText => status?.LastVerifiedMode?.DisplayName() ?? "Unknown";
    public string RawModeSummaryText => status?.LastVerifiedRawMode is int raw
        ? string.Format(CultureInfo.InvariantCulture, "Raw {0}", raw)
        : "Raw unavailable";
    public string PowerSummaryText => status?.AcState switch
    {
        AcPowerState.Connected => "AC connected",
        AcPowerState.Disconnected => "On battery",
        _ => "Power unknown",
    };
    public string ChargingSummaryText => status?.ChargingState switch
    {
        BatteryChargingState.Charging => "Charging",
        BatteryChargingState.NotCharging => "Not charging",
        _ => "Charging unknown",
    };
    public string PowerRateDetailText => StatusFormatter.BuildPowerRateDetail(status);
    public bool IsChargingOrBoosting => StatusFormatter.IsChargingOrBoosting(status);

    public string ThirdFactLabel => StatusFormatter.BuildThirdFactCard(status).Label;
    public string ThirdFactValue => StatusFormatter.BuildThirdFactCard(status).Value;
    public string ThirdFactSubtext => StatusFormatter.BuildThirdFactCard(status).Subtext;

    public string StartupPreferenceText => Settings.StartWithWindows ? "Startup enabled" : "Startup disabled";
    public string StartupHealthTitle => !Settings.StartWithWindows
        ? "Disabled"
        : status is null
            ? "Unavailable"
            : status.StartupHealth.IsHealthy
                ? "Task registered"
                : status.StartupHealth.Detail.Contains("missing", StringComparison.OrdinalIgnoreCase)
                    ? "Task missing"
                    : "Needs repair";
    public string StartupHealthDetail => !Settings.StartWithWindows
        ? "Start with Windows is disabled."
        : status?.StartupHealth.Detail ?? "The Agent has not reported startup task health.";
    public bool ShowStartupRepair => Settings.StartWithWindows && status?.StartupHealth.IsHealthy == false;

    public bool ShowPauseWarning => status is not null
        && !status.GuardianEnabled
        && status.LastVerifiedMode is ChargingMode.Normal or ChargingMode.Rapid;
    public bool ShowTelemetryWarning => status?.GuardianState == GuardianState.TelemetryUnknown;
    public bool ShowFaultBanner => status is not null
        && !ShowTelemetryWarning
        && (status.StateIsFault()
            || !status.BackendAvailable
            || status.HighChargeDangerActive
            || !string.IsNullOrWhiteSpace(status.RuntimeJournalWarning));
    public bool ShowPlateauWarning => status is not null
        && status.ChargePlateauDetected
        && !ShowFaultBanner
        && !ShowTelemetryWarning;
    public bool ShowSettingsWarning => !string.IsNullOrWhiteSpace(status?.SettingsWarning);
    public string? SettingsWarningText => status?.SettingsWarning;
    public string PlateauWarningText => status?.ChargePlateauDetail ?? "Battery charge plateau detected during boost.";
    public string FaultShortText => StatusFormatter.BuildFaultHeadline(status);
    public string FaultText => StatusFormatter.BuildFaultShortDescription(status);
    public bool CanClearFault => !preview && IsConnected && status?.CanClearFault == true;
    public bool ShowClearFaultAction => IsConnected && status?.CanClearFault == true;

    public string HeartbeatText => status is null ? "No heartbeat" : StatusFormatter.FormatAge(status.HeartbeatTimestampUtc);
    public string LastUpdatedText => status is null ? "Waiting for Agent" : $"Updated {StatusFormatter.FormatAge(status.UpdatedTimestampUtc)}";
    public string BackendText => status?.Backend ?? "No backend observation";
    public string CapabilitiesText => status?.BackendCapabilities is null
        ? "Capabilities unavailable"
        : status.BackendCapabilities.CanSetRapid && status.BackendCapabilities.CanSetNormal
            ? "Normal, Conservation, and Rapid available"
            : "Backend capabilities incomplete";
    public bool HasTargetHold => status?.TargetHoldActive == true;
    public bool HasVerifiedConservation => status?.LastVerifiedMode == ChargingMode.Conservation;
    public bool IsTargetProtectionContext => StatusFormatter.IsTargetProtectionContext(status);
    public bool IsProtectedAtTarget => status?.IsProtectedAtTarget() == true;

    public bool CanChangeSettings => (IsConnected || preview) && !IsBusy;

    public bool CanSleepSafely =>
        IsConnected
        && !IsBusy
        && status?.GuardianEnabled == true
        && status.AcState == AcPowerState.Connected
        && status.ProtectionReduced
        && status.BatteryPercentage is int percentage
        && percentage >= Settings.BoostStartPercentage
        && (status.SecureTrigger ?? status.TargetPercentage) is int secureTrigger
        && percentage < secureTrigger
        && (status.RequestedBoostMode is ChargingMode.Normal or ChargingMode.Rapid
            || status.LastVerifiedMode is ChargingMode.Normal or ChargingMode.Rapid);

    public string SafeSleepToolTip => CanSleepSafely
        ? "Restore Conservation, verify it directly, and put Windows to sleep."
        : "Available during an active AC Guardian boost below target.";

    public string RailDescription
    {
        get
        {
            string current = BatteryValue is int battery ? $"Current {battery}%" : "Battery percentage unavailable";
            string target = status?.TargetPercentage is int targetValue ? $"target {targetValue}%" : "target unavailable";
            string state = !IsGuardianOn
                ? "automatic control paused and target not enforced"
                : status?.TargetHoldActive == true
                    ? "target hold active"
                    : "automatic control enabled";
            return $"Smart charge rail. {current}; {target}; {state}.";
        }
    }

    public string StatusJson
    {
        get
        {
            if (status is null)
            {
                return ConnectionDetail;
            }

            if (!ReferenceEquals(cachedStatusJsonSnapshot, status) || cachedStatusJson is null)
            {
                cachedStatusJsonSnapshot = status;
                cachedStatusJson = JsonSerializer.Serialize(status, StatusJsonOptions);
            }

            return cachedStatusJson;
        }
    }

    public IReadOnlyList<GuardianActivityEntry> RecentActivity =>
        status?.RecentActivity ?? Array.Empty<GuardianActivityEntry>();

    public void RequestInlineConfirmation(
        string title,
        string detail,
        string confirmLabel,
        SemanticTone tone,
        Func<Task> confirmAction)
    {
        IsQuickTargetOpen = false;
        SetActionFeedback(null);
        PendingConfirmation = new InlineConfirmationState(title, detail, confirmLabel, tone, confirmAction);
    }

    public void CancelInlineConfirmation()
    {
        PendingConfirmation = null;
        // Re-assert bound switch/segment states in case the user interacted with a control.
        OnPropertyChanged(nameof(IsGuardianOn));
        OnPropertyChanged(nameof(IsRapidSelected));
        OnPropertyChanged(nameof(IsStandardSelected));
    }

    public async Task ExecutePendingConfirmationAsync()
    {
        InlineConfirmationState? pending = PendingConfirmation;
        if (pending is null)
        {
            return;
        }

        PendingConfirmation = null;
        await pending.ConfirmAction();
    }

    public void ClearActionFeedback()
    {
        SetActionFeedback(null);
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (preview || isRefreshing)
        {
            return;
        }

        isRefreshing = true;
        OnPropertyChanged(nameof(IsRefreshing));
        try
        {
            AgentResponse response = await client.GetStatusAsync(TimeSpan.FromSeconds(4), cancellationToken);
            if (!response.Success || response.Status is null)
            {
                throw new InvalidOperationException(response.Error ?? "The Agent returned no status.");
            }

            lastError = null;
            SetStatus(response.Status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            bool wasConnected = connectionAvailable;
            connectionAvailable = false;
            lastError = exception.Message;
            NotifyAllStatusProperties();
            if (wasConnected)
            {
                ConnectionChanged?.Invoke(this, false);
            }
        }
        finally
        {
            isRefreshing = false;
            OnPropertyChanged(nameof(IsRefreshing));
        }
    }

    public async Task<bool> SetGuardianAsync(bool enabled)
    {
        if (preview)
        {
            return false;
        }

        return await RunBusyActionAsync(
            enabled ? "Enabling Guardian..." : "Pausing Guardian...",
            () => client.SetGuardianAsync(enabled, TimeSpan.FromSeconds(8)));
    }

    public async Task<bool> ApplySettingsAsync(GuardianSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (preview)
        {
            fallbackSettings = settings;
            NotifyAllStatusProperties();
            return true;
        }

        return await RunBusyActionAsync(
            "Applying settings...",
            () => client.ApplySettingsAsync(settings, TimeSpan.FromSeconds(10)));
    }

    public async Task<bool> QuickSetTargetAsync(int targetPercentage)
    {
        IsQuickTargetOpen = false;
        GuardianSettings current = Settings;
        if (current.TargetPercentage == targetPercentage)
        {
            return true;
        }

        int adjustedBoostStart = Math.Min(current.BoostStartPercentage, Math.Max(0, targetPercentage - current.StopLeadPercentage - 1));
        GuardianSettings updated = current with
        {
            TargetPercentage = targetPercentage,
            BoostStartPercentage = adjustedBoostStart,
            HighTargetAcknowledged = targetPercentage >= 95 ? current.HighTargetAcknowledged : false,
        };

        SettingsValidationResult validation = updated.Validate();
        if (!validation.IsValid)
        {
            SetActionFeedback(validation.Errors[0].Message);
            return false;
        }

        bool applied = await ApplySettingsAsync(updated);
        if (applied)
        {
            SetActionFeedback($"Target updated to {targetPercentage}%.");
        }
        else if (!string.IsNullOrWhiteSpace(lastError))
        {
            SetActionFeedback(lastError);
        }

        return applied;
    }

    public async Task<bool> SetStartupAsync(bool enabled)
    {
        if (preview)
        {
            return false;
        }

        return await RunBusyActionAsync(
            enabled ? "Updating startup task..." : "Removing startup task...",
            () => client.SetStartupAsync(enabled, TimeSpan.FromSeconds(10)));
    }

    public async Task<bool> RefreshStartupHealthAsync()
    {
        if (preview)
        {
            return false;
        }

        return await RunBusyActionAsync(
            "Checking startup task...",
            () => client.RefreshStartupHealthAsync(TimeSpan.FromSeconds(8)));
    }

    public async Task<bool> SleepSafelyAsync()
    {
        if (preview || !CanSleepSafely)
        {
            return false;
        }

        return await RunBusyActionAsync(
            "Restoring Conservation before sleep...",
            () => client.RequestSafeSleepAsync(TimeSpan.FromSeconds(10)));
    }

    public async Task<bool> ClearFaultAsync()
    {
        if (!CanClearFault)
        {
            return false;
        }

        return await RunBusyActionAsync(
            "Retrying verification...",
            () => client.ClearFaultAsync(TimeSpan.FromSeconds(10)));
    }

    public void SetTheme(ThemeMode theme) => SetPreferences(preferences with { Theme = theme });

    public void SetWidgetVisible(bool visible) => SetPreferences(preferences with { WidgetVisible = visible });

    public void SetWidgetPinned(bool pinned) => SetPreferences(preferences with { WidgetPinned = pinned });

    public void SetWidgetPosition(double left, double top)
    {
        if (preferences.WidgetLeft == left && preferences.WidgetTop == top)
        {
            return;
        }

        preferences = preferences with { WidgetLeft = left, WidgetTop = top };
        preferencesStore.Save(preferences);
        OnPropertyChanged(nameof(WidgetLeft));
        OnPropertyChanged(nameof(WidgetTop));
    }

    public void SetReduceMotion(bool reduceMotion) => SetPreferences(preferences with { ReduceMotion = reduceMotion });

    public void SetPreferences(UiPreferences updatedPreferences)
    {
        ArgumentNullException.ThrowIfNull(updatedPreferences);
        ThemeMode previousTheme = preferences.Theme;
        preferences = updatedPreferences;
        preferencesStore.Save(preferences);
        if (previousTheme != preferences.Theme)
        {
            ThemeManager.Apply(preferences.Theme);
        }

        OnPropertyChanged(nameof(Preferences));
        OnPropertyChanged(nameof(Theme));
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(WidgetVisible));
        OnPropertyChanged(nameof(WidgetPinned));
        OnPropertyChanged(nameof(WidgetLeft));
        OnPropertyChanged(nameof(WidgetTop));
        OnPropertyChanged(nameof(ReduceMotion));
        OnPropertyChanged(nameof(SilentStartup));
        OnPropertyChanged(nameof(NotificationsEnabled));
        OnPropertyChanged(nameof(OnboardingCompleted));
    }

    public void CompleteOnboarding()
    {
        if (preferences.OnboardingCompleted)
        {
            return;
        }

        SetPreferences(preferences with { OnboardingCompleted = true });
    }

    public void NotifyThemeChanged()
    {
        OnPropertyChanged(nameof(IsDarkTheme));
    }

    private async Task<bool> RunBusyActionAsync(string message, Func<Task<AgentResponse>> operation)
    {
        if (isBusy)
        {
            return false;
        }

        SetBusy(true, message);
        try
        {
            AgentResponse response = await operation();
            return ApplyResponse(response);
        }
        catch (Exception exception)
        {
            lastError = exception.Message;
            SetActionFeedback(exception.Message);
            bool wasConnected = connectionAvailable;
            connectionAvailable = false;
            NotifyAllStatusProperties();
            if (wasConnected)
            {
                ConnectionChanged?.Invoke(this, false);
            }

            return false;
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private void SetBusy(bool busy, string? message)
    {
        isBusy = busy;
        busyMessage = message;
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(BusyMessage));
        OnPropertyChanged(nameof(CanChangeSettings));
        OnPropertyChanged(nameof(CanSleepSafely));
        OnPropertyChanged(nameof(CanClearFault));
    }

    private void SetActionFeedback(string? message)
    {
        actionFeedback = message;
        OnPropertyChanged(nameof(ActionFeedback));
        OnPropertyChanged(nameof(HasActionFeedback));
    }

    private bool ApplyResponse(AgentResponse response)
    {
        if (!response.Success || response.Status is null)
        {
            lastError = response.Error ?? "The Agent rejected the request.";
            SetActionFeedback(lastError);
            NotifyAllStatusProperties();
            return false;
        }

        lastError = null;
        SetStatus(response.Status);
        return true;
    }

    private void SetStatus(AgentStatusSnapshot newStatus)
    {
        AgentStatusSnapshot? previous = status;
        bool wasConnected = connectionAvailable;
        bool materialChange = HasMaterialStatusChange(previous, newStatus) || !wasConnected;

        status = newStatus;
        fallbackSettings = newStatus.Settings ?? fallbackSettings;
        connectionAvailable = true;
        lastSuccessfulRefreshUtc = DateTimeOffset.UtcNow;

        if (materialChange)
        {
            NotifyAllStatusProperties();
        }
        else
        {
            // Steady-state 2s poll: only time-age properties changed; skip blasting 60+ bindings!
            OnPropertyChanged(nameof(HeartbeatText));
            OnPropertyChanged(nameof(LastUpdatedText));
            OnPropertyChanged(nameof(ConnectionDetail));
        }

        if (!wasConnected)
        {
            ConnectionChanged?.Invoke(this, true);
        }

        if (materialChange)
        {
            StatusChanged?.Invoke(this, newStatus);
        }
    }

    private static bool HasMaterialStatusChange(AgentStatusSnapshot? previous, AgentStatusSnapshot current)
    {
        if (previous is null)
        {
            return true;
        }

        return previous.GuardianState != current.GuardianState
            || previous.GuardianEnabled != current.GuardianEnabled
            || previous.ProtectionReduced != current.ProtectionReduced
            || previous.RequestedBoostMode != current.RequestedBoostMode
            || previous.LastVerifiedMode != current.LastVerifiedMode
            || previous.LastVerifiedRawMode != current.LastVerifiedRawMode
            || previous.BatteryPercentage != current.BatteryPercentage
            || previous.AcState != current.AcState
            || previous.ChargingState != current.ChargingState
            || previous.TargetPercentage != current.TargetPercentage
            || previous.SecureTrigger != current.SecureTrigger
            || previous.ResumeTrigger != current.ResumeTrigger
            || previous.TargetHoldActive != current.TargetHoldActive
            || previous.ResumeBelowPercentage != current.ResumeBelowPercentage
            || previous.SettingsRevision != current.SettingsRevision
            || previous.BackendAvailable != current.BackendAvailable
            || previous.StartupHealth.IsHealthy != current.StartupHealth.IsHealthy
            || previous.StartupHealth.State != current.StartupHealth.State
            || previous.RuntimeJournalWarning != current.RuntimeJournalWarning
            || previous.SettingsWarning != current.SettingsWarning
            || previous.ChargePlateauDetected != current.ChargePlateauDetected
            || previous.HighChargeDangerActive != current.HighChargeDangerActive
            || previous.SleepInhibitionActive != current.SleepInhibitionActive
            || previous.SleepInhibitionError != current.SleepInhibitionError
            || previous.CanClearFault != current.CanClearFault
            || previous.Telemetry?.ChargeRateMilliwatts != current.Telemetry?.ChargeRateMilliwatts
            || previous.Telemetry?.EstimatedTimeToTargetSeconds != current.Telemetry?.EstimatedTimeToTargetSeconds
            || previous.Telemetry?.EstimatedTimeRemainingSeconds != current.Telemetry?.EstimatedTimeRemainingSeconds
            || previous.Telemetry?.BatteryHealthPercentage != current.Telemetry?.BatteryHealthPercentage
            || previous.Telemetry?.TemperatureCelsius != current.Telemetry?.TemperatureCelsius
            || (previous.RecentActivity?.Count ?? 0) != (current.RecentActivity?.Count ?? 0);
    }

    private void NotifyAllStatusProperties()
    {
        // Single PropertyChanged(string.Empty) notifies all bindings cleanly when material state changed.
        OnPropertyChanged(string.Empty);
    }
}
