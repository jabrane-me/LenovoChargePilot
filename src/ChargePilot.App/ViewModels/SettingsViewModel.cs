using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using ChargePilot.Core;

namespace ChargePilot.App;

/// <summary>
/// Unified ViewModel for SettingsWindow covering Guardian settings (all 24+ fields),
/// live SettingsValidator validation + embedded SmartChargeRail preview, HighTargetAcknowledged
/// gating for 95-99%, live Theme preview, local UI preferences, Notifications, and About metadata.
/// </summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly MainViewModel mainViewModel;
    private readonly ThemeMode originalTheme;
    private GuardianSettings initialSettings;
    private UiPreferences initialPreferences;

    private bool guardianEnabled;
    private bool startWithWindows;
    private bool rapidBoostEnabled;
    private bool preventSleepWhileBoostCharging;
    private bool highTargetAcknowledged;

    private int targetPercentage;
    private int boostStartPercentage;
    private int stopLeadPercentage;
    private int rechargeHysteresisPercentage;

    private int activePollMs;
    private int idleAcPollMs;
    private int onBatteryPollMs;
    private int nearTargetPollMs;
    private int powerStatusPollMs;
    private int modeSettleDelayMs;
    private int modeVerificationTimeoutMs;
    private int modeWriteTimeoutMs;
    private int restoreRetryCount;
    private int restoreRetryDelayMs;
    private int startupInitDelayMs;
    private int shutdownRestoreTimeoutMs;
    private int telemetryGraceMs;
    private int chargePlateauMinutes;
    private int dangerMarginPercentage;
    private int dangerThresholdPercentage;
    private int criticalAlertRepeatSeconds;
    private int normalAlertRepeatSeconds;
    private int engineHeartbeatSeconds;
    private int agentRestartDelaySeconds;
    private int agentMaxRestartAttempts;

    private ThemeMode selectedTheme;
    private bool reduceMotion;
    private bool widgetVisible;
    private bool silentStartup;

    private bool isSaving;
    private string? saveError;
    private bool copiedVersionFeedback;
    private string signatureStatus = "Checking code signature...";
    private SettingsValidationResult validationResult = new(Array.Empty<SettingsValidationIssue>(), Array.Empty<SettingsValidationIssue>());

    public SettingsViewModel(MainViewModel mainViewModel)
    {
        this.mainViewModel = mainViewModel;
        initialSettings = mainViewModel.Settings;
        initialPreferences = mainViewModel.Preferences;
        originalTheme = initialPreferences.Theme;

        NotificationPreferences = NotificationPreferencesEditor.From(initialPreferences);
        NotificationPreferences.PropertyChanged += NotificationPreferences_PropertyChanged;
        mainViewModel.PropertyChanged += MainViewModel_PropertyChanged;

        LoadFromSettings(initialSettings);
        selectedTheme = initialPreferences.Theme;
        reduceMotion = initialPreferences.ReduceMotion;
        widgetVisible = initialPreferences.WidgetVisible;
        silentStartup = initialPreferences.SilentStartup;

        Revalidate();
        _ = LoadSignatureStatusAsync();
    }

    public MainViewModel MainViewModel => mainViewModel;
    public NotificationPreferencesEditor NotificationPreferences { get; }

    public bool GuardianEnabled
    {
        get => guardianEnabled;
        set
        {
            if (SetProperty(ref guardianEnabled, value))
            {
                OnPropertyChanged(nameof(GuardianStatusText));
                OnPropertyChanged(nameof(GuardianStatusCaption));
                OnPropertyChanged(nameof(GuardianHelperText));
                OnPropertyChanged(nameof(GuardianTone));
                NotifyDirtyState();
            }
        }
    }

    public bool StartWithWindows
    {
        get => startWithWindows;
        set
        {
            if (SetProperty(ref startWithWindows, value))
            {
                NotifyDirtyState();
            }
        }
    }

    public bool RapidBoostEnabled
    {
        get => rapidBoostEnabled;
        set
        {
            if (SetProperty(ref rapidBoostEnabled, value))
            {
                OnPropertyChanged(nameof(SelectedBoostIndex));
                OnPropertyChanged(nameof(PreviewStateTone));
                NotifyDirtyState();
            }
        }
    }

    public int SelectedBoostIndex
    {
        get => rapidBoostEnabled ? 1 : 0;
        set => RapidBoostEnabled = value == 1;
    }

    public bool PreventSleepWhileBoostCharging
    {
        get => preventSleepWhileBoostCharging;
        set
        {
            if (SetProperty(ref preventSleepWhileBoostCharging, value))
            {
                NotifyDirtyState();
            }
        }
    }

    public bool HighTargetAcknowledged
    {
        get => highTargetAcknowledged;
        set
        {
            if (SetProperty(ref highTargetAcknowledged, value))
            {
                Revalidate();
                NotifyDirtyState();
            }
        }
    }

    public int TargetPercentage
    {
        get => targetPercentage;
        set
        {
            if (SetProperty(ref targetPercentage, value))
            {
                if (value < 95 && highTargetAcknowledged)
                {
                    highTargetAcknowledged = false;
                    OnPropertyChanged(nameof(HighTargetAcknowledged));
                }

                OnChargePlanChanged();
            }
        }
    }

    public int BoostStartPercentage
    {
        get => boostStartPercentage;
        set { if (SetProperty(ref boostStartPercentage, value)) OnChargePlanChanged(); }
    }

    public int StopLeadPercentage
    {
        get => stopLeadPercentage;
        set { if (SetProperty(ref stopLeadPercentage, value)) OnChargePlanChanged(); }
    }

    public int RechargeHysteresisPercentage
    {
        get => rechargeHysteresisPercentage;
        set { if (SetProperty(ref rechargeHysteresisPercentage, value)) OnChargePlanChanged(); }
    }

    // All 20 Advanced timing, verification, safety, and supervisor recovery settings.
    public int ActivePollMs { get => activePollMs; set => SetAdvanced(ref activePollMs, value); }
    public int IdleAcPollMs { get => idleAcPollMs; set => SetAdvanced(ref idleAcPollMs, value); }
    public int OnBatteryPollMs { get => onBatteryPollMs; set => SetAdvanced(ref onBatteryPollMs, value); }
    public int NearTargetPollMs { get => nearTargetPollMs; set => SetAdvanced(ref nearTargetPollMs, value); }
    public int PowerStatusPollMs { get => powerStatusPollMs; set => SetAdvanced(ref powerStatusPollMs, value); }
    public int ModeSettleDelayMs { get => modeSettleDelayMs; set => SetAdvanced(ref modeSettleDelayMs, value); }
    public int ModeVerificationTimeoutMs { get => modeVerificationTimeoutMs; set => SetAdvanced(ref modeVerificationTimeoutMs, value); }
    public int ModeWriteTimeoutMs { get => modeWriteTimeoutMs; set => SetAdvanced(ref modeWriteTimeoutMs, value); }
    public int RestoreRetryCount { get => restoreRetryCount; set => SetAdvanced(ref restoreRetryCount, value); }
    public int RestoreRetryDelayMs { get => restoreRetryDelayMs; set => SetAdvanced(ref restoreRetryDelayMs, value); }
    public int StartupInitDelayMs { get => startupInitDelayMs; set => SetAdvanced(ref startupInitDelayMs, value); }
    public int ShutdownRestoreTimeoutMs { get => shutdownRestoreTimeoutMs; set => SetAdvanced(ref shutdownRestoreTimeoutMs, value); }
    public int TelemetryGraceMs { get => telemetryGraceMs; set => SetAdvanced(ref telemetryGraceMs, value); }
    public int ChargePlateauMinutes { get => chargePlateauMinutes; set => SetAdvanced(ref chargePlateauMinutes, value); }
    public int DangerMarginPercentage { get => dangerMarginPercentage; set => SetAdvanced(ref dangerMarginPercentage, value); }
    public int DangerThresholdPercentage { get => dangerThresholdPercentage; set => SetAdvanced(ref dangerThresholdPercentage, value); }
    public int CriticalAlertRepeatSeconds { get => criticalAlertRepeatSeconds; set => SetAdvanced(ref criticalAlertRepeatSeconds, value); }
    public int NormalAlertRepeatSeconds { get => normalAlertRepeatSeconds; set => SetAdvanced(ref normalAlertRepeatSeconds, value); }
    public int EngineHeartbeatSeconds { get => engineHeartbeatSeconds; set => SetAdvanced(ref engineHeartbeatSeconds, value); }
    public int AgentRestartDelaySeconds { get => agentRestartDelaySeconds; set => SetAdvanced(ref agentRestartDelaySeconds, value); }
    public int AgentMaxRestartAttempts { get => agentMaxRestartAttempts; set => SetAdvanced(ref agentMaxRestartAttempts, value); }

    public ThemeMode SelectedTheme
    {
        get => selectedTheme;
        set
        {
            if (SetProperty(ref selectedTheme, value))
            {
                OnPropertyChanged(nameof(SelectedThemeIndex));
                // Live theme preview! Reverted cleanly if user cancels Settings.
                ThemeManager.Apply(value);
                NotifyDirtyState();
            }
        }
    }

    public int SelectedThemeIndex
    {
        get => selectedTheme switch { ThemeMode.Light => 1, ThemeMode.Dark => 2, _ => 0 };
        set => SelectedTheme = value switch { 1 => ThemeMode.Light, 2 => ThemeMode.Dark, _ => ThemeMode.System };
    }

    public bool ReduceMotion
    {
        get => reduceMotion;
        set { if (SetProperty(ref reduceMotion, value)) NotifyDirtyState(); }
    }

    public bool WidgetVisible
    {
        get => widgetVisible;
        set { if (SetProperty(ref widgetVisible, value)) NotifyDirtyState(); }
    }

    public bool SilentStartup
    {
        get => silentStartup;
        set { if (SetProperty(ref silentStartup, value)) NotifyDirtyState(); }
    }

    public bool IsSaving
    {
        get => isSaving;
        private set
        {
            if (SetProperty(ref isSaving, value))
            {
                OnPropertyChanged(nameof(CanSave));
                OnPropertyChanged(nameof(SaveButtonLabel));
            }
        }
    }

    public string SaveButtonLabel => IsSaving ? "Saving..." : "Save settings";

    public string? SaveError
    {
        get => saveError;
        private set
        {
            if (SetProperty(ref saveError, value))
            {
                OnPropertyChanged(nameof(HasSaveError));
            }
        }
    }

    public bool HasSaveError => !string.IsNullOrWhiteSpace(saveError);

    public bool CopiedVersionFeedback
    {
        get => copiedVersionFeedback;
        private set => SetProperty(ref copiedVersionFeedback, value);
    }

    public string GuardianStatusText => GuardianEnabled ? "Guardian On" : "Automatic control paused";
    public string GuardianStatusCaption => GuardianEnabled ? "Protecting your battery" : "Observation only";
    public SemanticTone GuardianTone => GuardianEnabled ? SemanticTone.Success : SemanticTone.Warning;
    public string GuardianHelperText => GuardianEnabled
        ? "Automatic control is bounded and directly verified by the Agent."
        : "Guardian Off is observation-only. ChargePilot performs zero Lenovo mode writes.";

    public string StartupHealthTitle => mainViewModel.StartupHealthTitle;
    public SemanticTone StartupHealthTone => mainViewModel.StartupHealthTone;
    public bool ShowStartupRepair => mainViewModel.ShowStartupRepair;

    public int PreviewSecureTrigger => Math.Clamp(TargetPercentage - StopLeadPercentage, 0, 100);
    public int PreviewResumeTrigger => Math.Clamp(TargetPercentage - RechargeHysteresisPercentage, 0, 100);
    public int? PreviewBatteryValue => mainViewModel.BatteryValue ?? Math.Min(TargetPercentage, 72);
    public SemanticTone PreviewStateTone => !GuardianEnabled
        ? SemanticTone.Warning
        : RapidBoostEnabled
            ? SemanticTone.Rapid
            : SemanticTone.Accent;

    public string SecureAndResumeSummary =>
        $"Secure at {PreviewSecureTrigger}%  \u00B7  Resume at \u2264{PreviewResumeTrigger}%  \u00B7  Boost starts at {BoostStartPercentage}%";

    public bool ShowElevatedTargetWarning => TargetPercentage is >= 86 and <= 94;
    public bool RequiresHighTargetAcknowledgement => TargetPercentage is >= 95 and <= 99;
    public bool HasValidationErrors => !validationResult.IsValid;
    public string ValidationErrorSummary => validationResult.IsValid
        ? string.Empty
        : string.Join(Environment.NewLine, validationResult.Errors.Select(static issue => issue.Message));

    public bool HasAgentSettingChanges => BuildGuardianSettings() != initialSettings;
    public bool HasPreferenceChanges => BuildPreferences() != initialPreferences;
    public bool HasChanges => HasAgentSettingChanges || HasPreferenceChanges;
    public bool CanSave => HasChanges && !HasValidationErrors && !IsSaving && mainViewModel.CanChangeSettings;

    public string VersionText { get; } = GetVersionText();
    public string PublisherText { get; } = GetPublisherText();
    public string SignatureStatus
    {
        get => signatureStatus;
        private set => SetProperty(ref signatureStatus, value);
    }

    public string InstallationPath { get; } = AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar);
    public string UserDataPath => System.IO.Path.GetDirectoryName(mainViewModel.PreferencesStore.Path) ?? string.Empty;

    public GuardianSettings BuildGuardianSettings() => new()
    {
        GuardianEnabled = GuardianEnabled,
        StartWithWindows = StartWithWindows,
        RapidBoostEnabled = RapidBoostEnabled,
        PreventSleepWhileBoostCharging = PreventSleepWhileBoostCharging,
        HighTargetAcknowledged = HighTargetAcknowledged,
        TargetPercentage = TargetPercentage,
        BoostStartPercentage = BoostStartPercentage,
        StopLeadPercentage = StopLeadPercentage,
        RechargeHysteresisPercentage = RechargeHysteresisPercentage,
        ActivePollIntervalMilliseconds = ActivePollMs,
        IdleAcPollIntervalMilliseconds = IdleAcPollMs,
        OnBatteryPollIntervalMilliseconds = OnBatteryPollMs,
        NearTargetPollIntervalMilliseconds = NearTargetPollMs,
        PowerStatusPollIntervalMilliseconds = PowerStatusPollMs,
        ModeSettleDelayMilliseconds = ModeSettleDelayMs,
        ModeVerificationTimeoutMilliseconds = ModeVerificationTimeoutMs,
        ModeWriteTimeoutMilliseconds = ModeWriteTimeoutMs,
        ConservationRestoreRetryCount = RestoreRetryCount,
        ConservationRestoreRetryDelayMilliseconds = RestoreRetryDelayMs,
        StartupInitializationDelayMilliseconds = StartupInitDelayMs,
        ShutdownRestoreTimeoutMilliseconds = ShutdownRestoreTimeoutMs,
        TelemetryUnknownGracePeriodMilliseconds = TelemetryGraceMs,
        ChargePlateauWarningMinutes = ChargePlateauMinutes,
        DangerMarginPercentage = DangerMarginPercentage,
        DangerThresholdPercentage = DangerThresholdPercentage,
        CriticalAlertRepeatSeconds = CriticalAlertRepeatSeconds,
        NormalAlertRepeatSeconds = NormalAlertRepeatSeconds,
        EngineHeartbeatSeconds = EngineHeartbeatSeconds,
        AgentRestartDelaySeconds = AgentRestartDelaySeconds,
        AgentMaximumRestartAttempts = AgentMaxRestartAttempts,
    };

    public UiPreferences BuildPreferences() =>
        NotificationPreferences.ToPreferences(initialPreferences) with
        {
            Theme = SelectedTheme,
            ReduceMotion = ReduceMotion,
            WidgetVisible = WidgetVisible,
            SilentStartup = SilentStartup,
        };

    public void CommitImmediateGuardianChange(bool enabled)
    {
        initialSettings = initialSettings with { GuardianEnabled = enabled };
        if (guardianEnabled != enabled)
        {
            guardianEnabled = enabled;
            OnPropertyChanged(nameof(GuardianEnabled));
            OnPropertyChanged(nameof(GuardianStatusText));
            OnPropertyChanged(nameof(GuardianStatusCaption));
            OnPropertyChanged(nameof(GuardianHelperText));
            OnPropertyChanged(nameof(GuardianTone));
        }

        NotifyDirtyState();
    }

    public void ResetChargePlanDefaults()
    {
        GuardianSettings defaults = GuardianSettings.Defaults;
        TargetPercentage = defaults.TargetPercentage;
        BoostStartPercentage = defaults.BoostStartPercentage;
        StopLeadPercentage = defaults.StopLeadPercentage;
        RechargeHysteresisPercentage = defaults.RechargeHysteresisPercentage;
        RapidBoostEnabled = defaults.RapidBoostEnabled;
        PreventSleepWhileBoostCharging = defaults.PreventSleepWhileBoostCharging;
        HighTargetAcknowledged = defaults.HighTargetAcknowledged;
    }

    public void ResetAdvancedDefaults()
    {
        GuardianSettings defaults = GuardianSettings.Defaults;
        ActivePollMs = defaults.ActivePollIntervalMilliseconds;
        IdleAcPollMs = defaults.IdleAcPollIntervalMilliseconds;
        OnBatteryPollMs = defaults.OnBatteryPollIntervalMilliseconds;
        NearTargetPollMs = defaults.NearTargetPollIntervalMilliseconds;
        PowerStatusPollMs = defaults.PowerStatusPollIntervalMilliseconds;
        ModeSettleDelayMs = defaults.ModeSettleDelayMilliseconds;
        ModeVerificationTimeoutMs = defaults.ModeVerificationTimeoutMilliseconds;
        ModeWriteTimeoutMs = defaults.ModeWriteTimeoutMilliseconds;
        RestoreRetryCount = defaults.ConservationRestoreRetryCount;
        RestoreRetryDelayMs = defaults.ConservationRestoreRetryDelayMilliseconds;
        StartupInitDelayMs = defaults.StartupInitializationDelayMilliseconds;
        ShutdownRestoreTimeoutMs = defaults.ShutdownRestoreTimeoutMilliseconds;
        TelemetryGraceMs = defaults.TelemetryUnknownGracePeriodMilliseconds;
        ChargePlateauMinutes = defaults.ChargePlateauWarningMinutes;
        DangerMarginPercentage = defaults.DangerMarginPercentage;
        DangerThresholdPercentage = defaults.DangerThresholdPercentage;
        CriticalAlertRepeatSeconds = defaults.CriticalAlertRepeatSeconds;
        NormalAlertRepeatSeconds = defaults.NormalAlertRepeatSeconds;
        EngineHeartbeatSeconds = defaults.EngineHeartbeatSeconds;
        AgentRestartDelaySeconds = defaults.AgentRestartDelaySeconds;
        AgentMaxRestartAttempts = defaults.AgentMaximumRestartAttempts;
    }

    public async Task<bool> SaveAsync(Action<bool>? applyWidgetVisibility = null)
    {
        SaveError = null;
        Revalidate();
        if (HasValidationErrors)
        {
            SaveError = ValidationErrorSummary;
            return false;
        }

        IsSaving = true;
        try
        {
            GuardianSettings nextSettings = BuildGuardianSettings();
            bool agentSettingsChanged = nextSettings != initialSettings;
            bool startupChanged = nextSettings.StartWithWindows != initialSettings.StartWithWindows;

            if (agentSettingsChanged)
            {
                if (!await mainViewModel.ApplySettingsAsync(nextSettings))
                {
                    SaveError = mainViewModel.LastError ?? "The Agent rejected the settings.";
                    return false;
                }

                // Update baseline for everything except StartWithWindows until startup call succeeds.
                initialSettings = nextSettings with { StartWithWindows = initialSettings.StartWithWindows };
            }

            if (startupChanged)
            {
                if (!await mainViewModel.SetStartupAsync(nextSettings.StartWithWindows))
                {
                    SaveError = mainViewModel.LastError ?? "The Agent could not update the startup task.";
                    NotifyDirtyState();
                    return false;
                }

                initialSettings = nextSettings;
            }
            else if (agentSettingsChanged)
            {
                initialSettings = nextSettings;
            }

            UiPreferences nextPreferences = BuildPreferences();
            mainViewModel.SetPreferences(nextPreferences);
            initialPreferences = nextPreferences;
            applyWidgetVisibility?.Invoke(WidgetVisible);

            NotifyDirtyState();
            return true;
        }
        finally
        {
            IsSaving = false;
        }
    }

    public void RevertLiveThemePreview()
    {
        if (ThemeManager.ConfiguredMode != originalTheme && !HasSavedTheme())
        {
            ThemeManager.Apply(originalTheme);
        }
    }

    public string BuildVersionInformation() =>
        $"ChargePilot\nIntelligent Battery Guardian\nVersion: {VersionText}\nPublisher: {PublisherText}\n{SignatureStatus}\nInstallation: {InstallationPath}\nUser data: {UserDataPath}";

    public async Task ShowCopiedVersionFeedbackAsync()
    {
        CopiedVersionFeedback = true;
        await Task.Delay(2000);
        CopiedVersionFeedback = false;
    }

    public void Detach()
    {
        NotificationPreferences.PropertyChanged -= NotificationPreferences_PropertyChanged;
        mainViewModel.PropertyChanged -= MainViewModel_PropertyChanged;
    }

    private bool HasSavedTheme() => initialPreferences.Theme == selectedTheme;

    private void LoadFromSettings(GuardianSettings settings)
    {
        guardianEnabled = settings.GuardianEnabled;
        startWithWindows = settings.StartWithWindows;
        rapidBoostEnabled = settings.RapidBoostEnabled;
        preventSleepWhileBoostCharging = settings.PreventSleepWhileBoostCharging;
        highTargetAcknowledged = settings.HighTargetAcknowledged;
        targetPercentage = settings.TargetPercentage;
        boostStartPercentage = settings.BoostStartPercentage;
        stopLeadPercentage = settings.StopLeadPercentage;
        rechargeHysteresisPercentage = settings.RechargeHysteresisPercentage;

        activePollMs = settings.ActivePollIntervalMilliseconds;
        idleAcPollMs = settings.IdleAcPollIntervalMilliseconds;
        onBatteryPollMs = settings.OnBatteryPollIntervalMilliseconds;
        nearTargetPollMs = settings.NearTargetPollIntervalMilliseconds;
        powerStatusPollMs = settings.PowerStatusPollIntervalMilliseconds;
        modeSettleDelayMs = settings.ModeSettleDelayMilliseconds;
        modeVerificationTimeoutMs = settings.ModeVerificationTimeoutMilliseconds;
        modeWriteTimeoutMs = settings.ModeWriteTimeoutMilliseconds;
        restoreRetryCount = settings.ConservationRestoreRetryCount;
        restoreRetryDelayMs = settings.ConservationRestoreRetryDelayMilliseconds;
        startupInitDelayMs = settings.StartupInitializationDelayMilliseconds;
        shutdownRestoreTimeoutMs = settings.ShutdownRestoreTimeoutMilliseconds;
        telemetryGraceMs = settings.TelemetryUnknownGracePeriodMilliseconds;
        chargePlateauMinutes = settings.ChargePlateauWarningMinutes;
        dangerMarginPercentage = settings.DangerMarginPercentage;
        dangerThresholdPercentage = settings.DangerThresholdPercentage;
        criticalAlertRepeatSeconds = settings.CriticalAlertRepeatSeconds;
        normalAlertRepeatSeconds = settings.NormalAlertRepeatSeconds;
        engineHeartbeatSeconds = settings.EngineHeartbeatSeconds;
        agentRestartDelaySeconds = settings.AgentRestartDelaySeconds;
        agentMaxRestartAttempts = settings.AgentMaximumRestartAttempts;
    }

    private void SetAdvanced(ref int field, int value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (SetProperty(ref field, value, propertyName))
        {
            Revalidate();
            NotifyDirtyState();
        }
    }

    private void OnChargePlanChanged()
    {
        Revalidate();
        OnPropertyChanged(nameof(PreviewSecureTrigger));
        OnPropertyChanged(nameof(PreviewResumeTrigger));
        OnPropertyChanged(nameof(SecureAndResumeSummary));
        OnPropertyChanged(nameof(ShowElevatedTargetWarning));
        OnPropertyChanged(nameof(RequiresHighTargetAcknowledgement));
        NotifyDirtyState();
    }

    private void Revalidate()
    {
        validationResult = BuildGuardianSettings().Validate();
        OnPropertyChanged(nameof(HasValidationErrors));
        OnPropertyChanged(nameof(ValidationErrorSummary));
        OnPropertyChanged(nameof(CanSave));
    }

    private void NotifyDirtyState()
    {
        OnPropertyChanged(nameof(HasAgentSettingChanges));
        OnPropertyChanged(nameof(HasPreferenceChanges));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(CanSave));
    }

    private void NotificationPreferences_PropertyChanged(object? sender, PropertyChangedEventArgs e) => NotifyDirtyState();

    private void MainViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(MainViewModel.StartupHealthTitle)
                or nameof(MainViewModel.StartupHealthTone)
                or nameof(MainViewModel.ShowStartupRepair)
                or nameof(MainViewModel.CanChangeSettings))
        {
            OnPropertyChanged(nameof(StartupHealthTitle));
            OnPropertyChanged(nameof(StartupHealthTone));
            OnPropertyChanged(nameof(ShowStartupRepair));
            OnPropertyChanged(nameof(CanSave));
        }
    }

    private async Task LoadSignatureStatusAsync()
    {
        string result = await Task.Run(ResolveSignatureStatus);
        System.Windows.Application? app = System.Windows.Application.Current;
        if (app is not null)
        {
            await app.Dispatcher.InvokeAsync(() => SignatureStatus = result);
        }
        else
        {
            SignatureStatus = result;
        }
    }

    private static string ResolveSignatureStatus()
    {
        string path = Environment.ProcessPath
            ?? System.IO.Path.Combine(AppContext.BaseDirectory, "ChargePilot.App.exe");
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
        {
            return "Code signature: Not signed (unsigned release)";
        }

        try
        {
            X509Certificate2? certificate = TryLoadAuthenticodeCertificate(path);
            if (certificate is null)
            {
                return "Code signature: Not signed (unsigned release)";
            }

            using (certificate)
            {
                return $"Code signature: Signed ({certificate.GetNameInfo(X509NameType.SimpleName, false)})";
            }
        }
        catch
        {
            return "Code signature: Not signed (unsigned release)";
        }
    }

    private static X509Certificate2? TryLoadAuthenticodeCertificate(string path)
    {
        try
        {
#pragma warning disable SYSLIB0057 // Fallback Authenticode file check on .NET 8 when X509CertificateLoader lacks signed-PE overload
            using X509Certificate raw = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            return new X509Certificate2(raw);
        }
        catch
        {
            return null;
        }
    }

    private static string GetVersionText()
    {
        Assembly assembly = Assembly.GetEntryAssembly() ?? typeof(SettingsViewModel).Assembly;
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            int plusIndex = informational.IndexOf('+');
            return plusIndex > 0 ? informational[..plusIndex] : informational;
        }

        Version? version = assembly.GetName().Version;
        return version is null ? "0.3.0" : string.Format(CultureInfo.InvariantCulture, "{0}.{1}.{2}", version.Major, version.Minor, version.Build);
    }

    private static string GetPublisherText()
    {
        Assembly assembly = Assembly.GetEntryAssembly() ?? typeof(SettingsViewModel).Assembly;
        string? company = assembly.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company;
        return string.IsNullOrWhiteSpace(company) ? "Jabrane Merizak" : company;
    }
}
