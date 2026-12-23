using System.IO;
using System.Reflection;
using ChargePilot.App;
using ChargePilot.Core;
using Xunit;

namespace ChargePilot.App.Tests;

public sealed class PreferencesAndNotificationsTests
{
    [Fact]
    public void UiPreferencesStoreRoundTripPreservesEveryPropertyAcrossRestart()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"chargepilot-pref-rt-{Guid.NewGuid():N}");
        string filePath = Path.Combine(tempDir, "ui-preferences.json");
        try
        {
            var store = new UiPreferencesStore(filePath);
            UiPreferences custom = new(
                Theme: ThemeMode.Dark,
                WidgetVisible: true,
                OnboardingCompleted: true,
                ReduceMotion: true,
                WidgetPinned: true,
                WidgetLeft: 1240.5,
                WidgetTop: 420.25,
                SilentStartup: false,
                NotificationsEnabled: false,
                AppStartedNotification: true,
                AgentConnectedNotification: true,
                AgentDisconnectedNotification: false,
                AgentReconnectedNotification: true,
                StartupRepairRequiredNotification: false,
                StandardBoostStartedNotification: false,
                RapidBoostStartedNotification: false,
                SecureTriggerReachedNotification: true,
                TargetSecuredNotification: false,
                RechargeSessionResumedNotification: false,
                AcDisconnectedDuringSessionNotification: true,
                AcReconnectedDuringSessionNotification: true,
                GuardianEnabledNotification: true,
                AutomaticControlPausedNotification: false,
                ChargePlanChangedNotification: true,
                ModeVerificationFailedNotification: false,
                ConservationRestorationFailedNotification: false,
                BackendUnavailableNotification: false,
                BatteryTelemetryUnavailableNotification: false,
                StartupTaskUnhealthyNotification: false,
                GuardianCannotEnforceTargetNotification: false);

            store.SaveImmediate(custom);

            var reloadedStore = new UiPreferencesStore(filePath);
            UiPreferences loaded = reloadedStore.Load();

            Assert.Equal(custom, loaded);
            Assert.Null(reloadedStore.LastLoadMigration);
            Assert.Empty(Directory.EnumerateFiles(tempDir, "*.TMP"));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void UiPreferencesStoreLoadsLivePascalCaseSchemaV2WithoutWipingValues()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"chargepilot-pref-pascal-{Guid.NewGuid():N}");
        string filePath = Path.Combine(tempDir, "ui-preferences.json");
        try
        {
            Directory.CreateDirectory(tempDir);
            // Exact PascalCase schema v2 envelope format produced on user's live machine.
            const string livePascalJson = """
            {
              "SchemaVersion": 2,
              "Preferences": {
                "Theme": 2,
                "WidgetVisible": true,
                "OnboardingCompleted": true,
                "ReduceMotion": true,
                "WidgetPinned": true,
                "WidgetLeft": 800,
                "WidgetTop": 300,
                "SilentStartup": false,
                "NotificationsEnabled": true,
                "AppStartedNotification": true
              }
            }
            """;
            File.WriteAllText(filePath, livePascalJson);

            var store = new UiPreferencesStore(filePath);
            UiPreferences loaded = store.Load();

            Assert.Equal(ThemeMode.Dark, loaded.Theme);
            Assert.True(loaded.WidgetVisible);
            Assert.True(loaded.OnboardingCompleted);
            Assert.True(loaded.ReduceMotion);
            Assert.True(loaded.WidgetPinned);
            Assert.Equal(800, loaded.WidgetLeft);
            Assert.Equal(300, loaded.WidgetTop);
            Assert.False(loaded.SilentStartup);
            Assert.True(loaded.AppStartedNotification);
            Assert.Null(store.LastLoadMigration);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void UiPreferencesStoreMigratesLegacyFlatPreferencesAndHandlesCorruptJson()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"chargepilot-pref-legacy-{Guid.NewGuid():N}");
        string filePath = Path.Combine(tempDir, "ui-preferences.json");
        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(filePath, """{"Theme": 1, "ReduceMotion": true, "WidgetPinned": true}""");

            var store = new UiPreferencesStore(filePath);
            UiPreferences migrated = store.Load();
            store.Flush(TimeSpan.FromSeconds(2));

            Assert.Equal(ThemeMode.Light, migrated.Theme);
            Assert.True(migrated.ReduceMotion);
            Assert.True(migrated.WidgetPinned);
            Assert.NotNull(store.LastLoadMigration);

            File.WriteAllText(filePath, "{ not valid json ");
            UiPreferences fallback = store.Load();
            Assert.Equal(new UiPreferences(), fallback);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void EveryNotificationKindIsMappedInPreferenceDefaultsAndEditor()
    {
        UiPreferences allEnabled = new(
            NotificationsEnabled: true,
            AppStartedNotification: true,
            AgentConnectedNotification: true,
            AgentDisconnectedNotification: true,
            AgentReconnectedNotification: true,
            StartupRepairRequiredNotification: true,
            StandardBoostStartedNotification: true,
            RapidBoostStartedNotification: true,
            SecureTriggerReachedNotification: true,
            TargetSecuredNotification: true,
            RechargeSessionResumedNotification: true,
            AcDisconnectedDuringSessionNotification: true,
            AcReconnectedDuringSessionNotification: true,
            GuardianEnabledNotification: true,
            AutomaticControlPausedNotification: true,
            ChargePlanChangedNotification: true,
            ModeVerificationFailedNotification: true,
            ConservationRestorationFailedNotification: true,
            BackendUnavailableNotification: true,
            BatteryTelemetryUnavailableNotification: true,
            StartupTaskUnhealthyNotification: true,
            GuardianCannotEnforceTargetNotification: true);

        UiPreferences allDisabled = new(
            NotificationsEnabled: true,
            AppStartedNotification: false,
            AgentConnectedNotification: false,
            AgentDisconnectedNotification: false,
            AgentReconnectedNotification: false,
            StartupRepairRequiredNotification: false,
            StandardBoostStartedNotification: false,
            RapidBoostStartedNotification: false,
            SecureTriggerReachedNotification: false,
            TargetSecuredNotification: false,
            RechargeSessionResumedNotification: false,
            AcDisconnectedDuringSessionNotification: false,
            AcReconnectedDuringSessionNotification: false,
            GuardianEnabledNotification: false,
            AutomaticControlPausedNotification: false,
            ChargePlanChangedNotification: false,
            ModeVerificationFailedNotification: false,
            ConservationRestorationFailedNotification: false,
            BackendUnavailableNotification: false,
            BatteryTelemetryUnavailableNotification: false,
            StartupTaskUnhealthyNotification: false,
            GuardianCannotEnforceTargetNotification: false);

        NotificationKind[] allKinds = Enum.GetValues<NotificationKind>();
        Assert.Equal(21, allKinds.Length);

        foreach (NotificationKind kind in allKinds)
        {
            Assert.True(NotificationPreferenceDefaults.IsEnabled(allEnabled, kind), $"{kind} must be enabled when all toggles are true.");
            Assert.False(NotificationPreferenceDefaults.IsEnabled(allDisabled, kind), $"{kind} must be disabled when all toggles are false.");
        }

        // Verify NotificationPreferencesEditor exposes 1 master + 21 event toggles = 22 bool properties with zero dead extras.
        PropertyInfo[] boolProps = typeof(NotificationPreferencesEditor)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(bool))
            .ToArray();
        Assert.Equal(22, boolProps.Length);
    }

    [Fact]
    public void NotificationCatalogEmitsPreviouslyMissingTransitionsAndDeduplicates()
    {
        AgentStatusSnapshot hold = PreviewScenarios.Create("hold");
        AgentStatusSnapshot standard = PreviewScenarios.Create("standard");
        AgentStatusSnapshot paused = PreviewScenarios.Create("guardian-off");
        AgentStatusSnapshot onBattery = PreviewScenarios.Create("on-battery");

        // Resumed from hold -> RechargeSessionResumed
        NotificationContent? resumed = NotificationCatalog.Build(hold, standard);
        Assert.Equal(NotificationKind.RechargeSessionResumed, resumed?.Kind);

        // Guardian re-enabled -> GuardianEnabled
        NotificationContent? enabled = NotificationCatalog.Build(paused, hold);
        Assert.Equal(NotificationKind.GuardianEnabled, enabled?.Kind);

        // AC reconnected -> ChargerReconnected
        NotificationContent? reconnected = NotificationCatalog.Build(onBattery, hold with { TargetHoldActive = false });
        Assert.Equal(NotificationKind.ChargerReconnected, reconnected?.Kind);

        // Charge plan changed -> ChargePlanChanged
        AgentStatusSnapshot changedPlan = hold with
        {
            SettingsRevision = hold.SettingsRevision + 1,
            TargetPercentage = 85,
            SecureTrigger = 84,
            ResumeTrigger = 80,
        };
        NotificationContent? planNotice = NotificationCatalog.Build(hold, changedPlan);
        Assert.Equal(NotificationKind.ChargePlanChanged, planNotice?.Kind);

        // Plateau / SleepInhibitionFailed -> GuardianCannotEnforceTarget
        NotificationContent? sleepNotice = NotificationCatalog.Build(standard, PreviewScenarios.Create("sleep-failed"));
        Assert.Equal(NotificationKind.GuardianCannotEnforceTarget, sleepNotice?.Kind);

        // Deduplicator enforces cooldown
        var deduplicator = new NotificationDeduplicator();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.True(deduplicator.TryAccept(planNotice!, now, TimeSpan.FromMinutes(5)));
        Assert.False(deduplicator.TryAccept(planNotice!, now.AddSeconds(10), TimeSpan.FromMinutes(5)));
        Assert.True(deduplicator.TryAccept(planNotice!, now.AddMinutes(6), TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void NotificationPreferencesEditorRaisesPropertyChangedForIndividualToggles()
    {
        NotificationPreferencesEditor editor = NotificationPreferencesEditor.From(new UiPreferences());
        var changed = new List<string?>();
        editor.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        editor.NotificationsEnabled = false;
        editor.RapidBoostStarted = false;

        Assert.Contains(nameof(NotificationPreferencesEditor.NotificationsEnabled), changed);
        Assert.Contains(nameof(NotificationPreferencesEditor.RapidBoostStarted), changed);
    }

    [Fact]
    public void SilentStartupSuppressesRoutineStartupOnlyNeverWarningsOrReconnects()
    {
        var policy = new NotificationPolicy();
        UiPreferences prefs = new(
            SilentStartup: true,
            NotificationsEnabled: true,
            AppStartedNotification: true,
            AgentConnectedNotification: true,
            AgentReconnectedNotification: true,
            ModeVerificationFailedNotification: true);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        Assert.False(policy.TryAccept(
            new(NotificationKind.AppStarted, "Started", "In tray", NotificationSeverity.Informational),
            prefs, startupContext: true, initialConnection: true, now));

        Assert.False(policy.TryAccept(
            new(NotificationKind.AgentConnected, "Connected", "Ready", NotificationSeverity.Informational),
            prefs, startupContext: true, initialConnection: true, now));

        Assert.True(policy.TryAccept(
            new(NotificationKind.AgentReconnected, "Reconnected", "Ready", NotificationSeverity.Informational),
            prefs, startupContext: true, initialConnection: false, now));

        Assert.True(policy.TryAccept(
            new(NotificationKind.ModeVerificationFailed, "Fault", "Not verified", NotificationSeverity.Error, "Open diagnostics"),
            prefs, startupContext: true, initialConnection: true, now));
    }

    [Fact]
    public void TrayIconMappingMatchesSemanticStatesIncludingProtectedBelowBoostStart()
    {
        Assert.Equal(TrayVisualState.Paused, TrayIconFactory.FromStatus(PreviewScenarios.Create("guardian-off")));
        Assert.Equal(TrayVisualState.Standard, TrayIconFactory.FromStatus(PreviewScenarios.Create("standard")));
        Assert.Equal(TrayVisualState.Rapid, TrayIconFactory.FromStatus(PreviewScenarios.Create("rapid")));
        Assert.Equal(TrayVisualState.Failure, TrayIconFactory.FromStatus(PreviewScenarios.Create("fault")));
        Assert.Equal(TrayVisualState.Failure, TrayIconFactory.FromStatus(PreviewScenarios.Create("sleep-failed")));
        Assert.Equal(TrayVisualState.Attention, TrayIconFactory.FromStatus(PreviewScenarios.Create("securing")));
        Assert.Equal(TrayVisualState.Attention, TrayIconFactory.FromStatus(PreviewScenarios.Create("startup-missing")));
        Assert.Equal(TrayVisualState.Attention, TrayIconFactory.FromStatus(null, isConnected: false));
        Assert.Equal(TrayVisualState.Protected, TrayIconFactory.FromStatus(PreviewScenarios.Create("hold")));
        Assert.Equal(TrayVisualState.Protected, TrayIconFactory.FromStatus(PreviewScenarios.Create("low-charge")));

        string tooltip = TrayIconFactory.BuildTooltip(PreviewScenarios.Create("standard"));
        Assert.Contains("68%", tooltip, StringComparison.Ordinal);
        Assert.True(tooltip.Length <= 63);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup races.
        }
    }
}
