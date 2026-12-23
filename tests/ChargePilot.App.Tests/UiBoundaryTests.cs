using System.Globalization;
using System.IO;
using System.Xml.Linq;
using ChargePilot.App;
using ChargePilot.Client;
using ChargePilot.Core;
using Xunit;

namespace ChargePilot.App.Tests;

public sealed class UiBoundaryTests
{
    [Fact]
    public void AppReferencesOnlyClientAndCoreForChargePilotControl()
    {
        string[] references = typeof(MainViewModel)
            .Assembly
            .GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain("ChargePilot.Engine", references);
        Assert.DoesNotContain("ChargePilot.Lenovo", references);
        Assert.DoesNotContain("ChargePilot.Probe", references);
        Assert.DoesNotContain("ChargePilot.Telemetry", references);
        Assert.Contains("ChargePilot.Client", references);
        Assert.Contains("ChargePilot.Core", references);
    }

    [Fact]
    public void GuardianOffUsesHonestPausedLanguageAndNeverClaimsSuccess()
    {
        AgentStatusSnapshot status = PreviewScenarios.Create("guardian-off");
        MainViewModel viewModel = CreatePreviewViewModel(status);

        Assert.False(status.GuardianEnabled);
        Assert.Equal(ChargingMode.Normal, status.LastVerifiedMode);
        Assert.Equal("Automatic control paused", viewModel.GuardianTitle);
        Assert.Equal(SemanticTone.Warning, viewModel.StateTone);
        Assert.Equal(SemanticTone.Warning, viewModel.GuardianTone);
        Assert.Equal(SemanticTone.Accent, viewModel.ModeTone);
        Assert.Equal(StateIconKind.Paused, viewModel.StateIcon);
        Assert.Equal("Paused", viewModel.GuardianStateLabel);
        Assert.True(viewModel.ShowPauseWarning);
        Assert.Contains("not enforced", viewModel.HeroSupportText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not enforced", viewModel.RailDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("hold", ChargingMode.Conservation, GuardianState.HoldingAtTarget, SemanticTone.Success, StateIconKind.ProtectedShield)]
    [InlineData("standard", ChargingMode.Normal, GuardianState.BoostingStandard, SemanticTone.Accent, StateIconKind.StandardBoost)]
    [InlineData("rapid", ChargingMode.Rapid, GuardianState.BoostingRapid, SemanticTone.Rapid, StateIconKind.RapidBoost)]
    [InlineData("guardian-off", ChargingMode.Normal, GuardianState.GuardianOffObserving, SemanticTone.Warning, StateIconKind.Paused)]
    [InlineData("on-battery", ChargingMode.Conservation, GuardianState.OnBatteryGuardianOn, SemanticTone.Neutral, StateIconKind.OnBattery)]
    [InlineData("securing", ChargingMode.Conservation, GuardianState.SecuringAtTarget, SemanticTone.Warning, StateIconKind.Attention)]
    [InlineData("low-charge", ChargingMode.Conservation, GuardianState.ProtectedBelowBoostStart, SemanticTone.Success, StateIconKind.ProtectedShield)]
    [InlineData("unknown", null, GuardianState.TelemetryUnknown, SemanticTone.Warning, StateIconKind.Attention)]
    [InlineData("fault", null, GuardianState.ModeVerificationFailed, SemanticTone.Danger, StateIconKind.Failure)]
    [InlineData("restore-failed", null, GuardianState.ProtectionRestoreFailed, SemanticTone.Danger, StateIconKind.Failure)]
    [InlineData("sleep-failed", ChargingMode.Conservation, GuardianState.SleepInhibitionFailed, SemanticTone.Danger, StateIconKind.Failure)]
    public void PreviewScenariosMapToTruthfulSemanticTonesAndIcons(
        string scenario,
        ChargingMode? expectedMode,
        GuardianState expectedState,
        SemanticTone expectedTone,
        StateIconKind expectedIcon)
    {
        AgentStatusSnapshot status = PreviewScenarios.Create(scenario);
        MainViewModel viewModel = CreatePreviewViewModel(status);

        Assert.Equal(expectedMode, status.LastVerifiedMode);
        Assert.Equal(expectedState, status.GuardianState);
        Assert.Equal(expectedTone, viewModel.StateTone);
        Assert.Equal(expectedIcon, viewModel.StateIcon);

        if (expectedMode is null)
        {
            Assert.NotEqual(SemanticTone.Success, viewModel.ModeTone);
        }
    }

    [Fact]
    public void DisconnectedPreviewDoesNotInventTelemetryOrClaimSuccess()
    {
        var viewModel = new MainViewModel(
            new ChargePilotAgentClient("preview-pipe"),
            CreateTempStore(),
            previewStatus: null,
            previewMode: true);

        Assert.False(viewModel.IsConnected);
        Assert.Equal("Agent unavailable", viewModel.StateChipText);
        Assert.Equal(SemanticTone.Warning, viewModel.StateTone);
        Assert.Equal(SemanticTone.Warning, viewModel.GuardianTone);
        Assert.Equal("Unknown", viewModel.ModeSummaryText);
        Assert.NotEqual(SemanticTone.Success, viewModel.ModeTone);
        Assert.Contains("unavailable", viewModel.RailDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnknownTelemetryUsesAmberWarningInsteadOfFailureBanner()
    {
        MainViewModel viewModel = CreatePreviewViewModel(PreviewScenarios.Create("unknown"));

        Assert.True(viewModel.ShowTelemetryWarning);
        Assert.False(viewModel.ShowFaultBanner);
        Assert.Equal(SemanticTone.Warning, viewModel.StateTone);
        Assert.False(viewModel.HasBatteryPercentage);
        Assert.Equal(string.Empty, viewModel.BatteryPercentageText);
        Assert.Equal("\u2014", viewModel.BatteryDisplay);
    }

    [Fact]
    public void ProtectionLanguageRequiresVerifiedConservationAndKnownChargingState()
    {
        AgentStatusSnapshot protectedStatus = PreviewScenarios.Create("hold");
        AgentStatusSnapshot securing = PreviewScenarios.Create("securing");
        AgentStatusSnapshot unknownCharging = protectedStatus with { ChargingState = BatteryChargingState.Unknown };
        AgentStatusSnapshot unverified = protectedStatus with { LastVerifiedMode = null, LastVerifiedRawMode = null };

        Assert.Equal("Protected at target", CreatePreviewViewModel(protectedStatus).GuardianTitle);
        Assert.Equal("Securing target", CreatePreviewViewModel(securing).GuardianTitle);
        Assert.Equal("Conservation verified", CreatePreviewViewModel(unknownCharging).GuardianTitle);

        MainViewModel unverifiedVm = CreatePreviewViewModel(unverified);
        Assert.Equal("Conservation not verified", unverifiedVm.GuardianTitle);
        Assert.Equal(SemanticTone.Warning, unverifiedVm.StateTone);
        Assert.DoesNotContain("Protected", unverifiedVm.RailStatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StartupPreferenceAndTaskHealthRemainSeparateAndTruthful()
    {
        MainViewModel missing = CreatePreviewViewModel(PreviewScenarios.Create("startup-missing"));
        Assert.Equal("Startup enabled", missing.StartupPreferenceText);
        Assert.Equal("Task missing", missing.StartupHealthTitle);
        Assert.Equal(SemanticTone.Warning, missing.StartupHealthTone);
        Assert.True(missing.ShowStartupRepair);

        MainViewModel healthy = CreatePreviewViewModel(PreviewScenarios.Create("hold"));
        Assert.Equal("Task registered", healthy.StartupHealthTitle);
        Assert.Equal(SemanticTone.Success, healthy.StartupHealthTone);
        Assert.False(healthy.ShowStartupRepair);

        AgentStatusSnapshot disabledStartup = PreviewScenarios.Create("hold") with
        {
            Settings = GuardianSettings.Defaults with { StartWithWindows = false },
        };
        MainViewModel disabled = CreatePreviewViewModel(disabledStartup);
        Assert.Equal("Startup disabled", disabled.StartupPreferenceText);
        Assert.Equal("Disabled", disabled.StartupHealthTitle);
        Assert.Equal(SemanticTone.Neutral, disabled.StartupHealthTone);
        Assert.False(disabled.ShowStartupRepair);
    }

    [Theory]
    [InlineData("battery-8", "8")]
    [InlineData("battery-81", "81")]
    [InlineData("high-charge", "90")]
    [InlineData("battery-99", "99")]
    [InlineData("full-charge", "100")]
    public void HeroPercentagePresentationKeepsNumericValueSeparateFromSuffix(string scenario, string expected)
    {
        MainViewModel viewModel = CreatePreviewViewModel(PreviewScenarios.Create(scenario));

        Assert.True(viewModel.HasBatteryPercentage);
        Assert.Equal(expected, viewModel.BatteryPercentageText);
        Assert.DoesNotContain('%', viewModel.BatteryPercentageText);
    }

    [Theory]
    [InlineData("standard", true)]
    [InlineData("rapid", true)]
    [InlineData("hold", false)]
    [InlineData("on-battery", false)]
    public void ChargeIndicatorTracksChargingOrBoostingState(string scenario, bool expected)
    {
        MainViewModel viewModel = CreatePreviewViewModel(PreviewScenarios.Create(scenario));
        Assert.Equal(expected, viewModel.IsChargingOrBoosting);
    }

    [Theory]
    [InlineData("hold")]
    [InlineData("standard")]
    [InlineData("rapid")]
    [InlineData("guardian-off")]
    [InlineData("on-battery")]
    [InlineData("above-target")]
    public void HeroSupportAndRailFooterAreNonEmptyAndNonDuplicative(string scenario)
    {
        MainViewModel viewModel = CreatePreviewViewModel(PreviewScenarios.Create(scenario));

        Assert.False(string.IsNullOrWhiteSpace(viewModel.HeroSupportText));
        Assert.False(string.IsNullOrWhiteSpace(viewModel.RailStatusText));
        Assert.NotEqual(viewModel.HeroSupportText, viewModel.RailStatusText);
    }

    [Fact]
    public void RichTelemetryFormattingUsesInvariantCultureAndDegradesGracefully()
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fr-FR");

            AgentStatusSnapshot rapid = PreviewScenarios.Create("rapid");
            MainViewModel rapidVm = CreatePreviewViewModel(rapid);
            Assert.True(rapidVm.HasHeroTelemetry);
            Assert.Contains("+54.8 W", rapidVm.HeroTelemetryText, StringComparison.Ordinal);
            Assert.Equal("Battery health", rapidVm.ThirdFactLabel);
            Assert.Contains("94%", rapidVm.ThirdFactValue, StringComparison.Ordinal);
            Assert.Contains("42.3 / 45.0 Wh", rapidVm.ThirdFactSubtext, StringComparison.Ordinal);

            var diagVm = new DiagnosticsViewModel(rapidVm);
            Assert.Contains("11.82 V", diagVm.TelemetrySummaryText, StringComparison.Ordinal);
            Assert.Contains("34.2\u00B0C", diagVm.TelemetrySummaryText, StringComparison.Ordinal);
            Assert.Contains("42.3 Wh", diagVm.TelemetryDetailText, StringComparison.Ordinal);
            Assert.Contains("Design 45.0 Wh", diagVm.TelemetryDetailText, StringComparison.Ordinal);
            diagVm.Detach();

            AgentStatusSnapshot noExtended = rapid with { Telemetry = null };
            MainViewModel fallbackVm = CreatePreviewViewModel(noExtended);
            Assert.False(fallbackVm.HasHeroTelemetry);
            Assert.Equal("Charge plan", fallbackVm.ThirdFactLabel);
            Assert.Contains("Target 80%", fallbackVm.ThirdFactValue, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void ThemeDictionariesDefineCompleteSemanticAndContrastTokenSet()
    {
        string root = FindRepositoryRoot();
        string[] requiredKeys =
        {
            "WindowBrush", "SurfaceBrush", "SurfaceAltBrush", "SurfaceHoverBrush", "SurfaceRaisedBrush",
            "TextBrush", "MutedTextBrush", "BorderBrush", "BorderStrongBrush", "DividerBrush",
            "AccentBrush", "AccentHoverBrush", "AccentSoftBrush",
            "SuccessBrush", "SuccessSoftBrush",
            "WarningBrush", "WarningSoftBrush",
            "DangerBrush", "DangerHoverBrush", "DangerSoftBrush",
            "RapidBrush", "RapidHoverBrush", "RapidSoftBrush",
            "OnAccentPillBrush", "OnSuccessPillBrush", "OnWarningPillBrush", "OnRapidPillBrush", "OnDangerPillBrush",
            "ProgressTrackBrush", "RailFillBrush", "FocusBrush", "ScrollThumbBrush", "ScrollThumbHoverBrush",
        };

        foreach (string themeFile in new[] { "Light.xaml", "Dark.xaml" })
        {
            string fullPath = Path.Combine(root, "src", "ChargePilot.App", "Themes", themeFile);
            XDocument doc = XDocument.Load(fullPath);
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            HashSet<string> keys = doc.Root!
                .Elements()
                .Select(e => e.Attribute(x + "Key")?.Value)
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k!)
                .ToHashSet(StringComparer.Ordinal);

            foreach (string required in requiredKeys)
            {
                Assert.True(keys.Contains(required), $"{themeFile} is missing required token '{required}'.");
            }
        }
    }

    [Fact]
    public void TrayControllerDoesNotUseDoubleClickFlickerHandler()
    {
        string root = FindRepositoryRoot();
        string trayControllerSource = File.ReadAllText(Path.Combine(root, "src", "ChargePilot.App", "Services", "TrayController.cs"));
        string appSource = File.ReadAllText(Path.Combine(root, "src", "ChargePilot.App", "App.xaml.cs"));

        Assert.DoesNotContain(".DoubleClick", trayControllerSource, StringComparison.Ordinal);
        Assert.DoesNotContain(".DoubleClick", appSource, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("rapid", true)]
    [InlineData("standard", true)]
    [InlineData("hold", false)]
    [InlineData("securing", false)]
    [InlineData("guardian-off", false)]
    [InlineData("on-battery", false)]
    [InlineData("low-charge", false)]
    [InlineData("fault", false)]
    [InlineData("unknown", false)]
    public async Task CanSleepSafelyMatchesActiveAcBoostStateAndPreviewNeverTriggersSleep(string scenario, bool expectedCanSleepSafely)
    {
        MainViewModel viewModel = CreatePreviewViewModel(PreviewScenarios.Create(scenario));

        Assert.Equal(expectedCanSleepSafely, viewModel.CanSleepSafely);
        Assert.False(await viewModel.SleepSafelyAsync());
    }

    [Fact]
    public void SettingsExpanderTemplatePropagatesForegroundToHeaderToggle()
    {
        string root = FindRepositoryRoot();
        string controlsXaml = File.ReadAllText(Path.Combine(root, "src", "ChargePilot.App", "Themes", "Controls.xaml"));
        int styleStart = controlsXaml.IndexOf("x:Key=\"SettingsExpanderStyle\"", StringComparison.Ordinal);
        Assert.True(styleStart >= 0, "SettingsExpanderStyle was not found in Controls.xaml.");
        string expanderSection = controlsXaml[styleStart..];

        Assert.Contains("x:Name=\"HeaderToggle\"", expanderSection, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"{TemplateBinding Foreground}\"", expanderSection, StringComparison.Ordinal);
        Assert.Contains("TextElement.Foreground=\"{TemplateBinding Foreground}\"", expanderSection, StringComparison.Ordinal);
    }

    internal static MainViewModel CreatePreviewViewModel(AgentStatusSnapshot status) =>
        new(
            new ChargePilotAgentClient("preview-pipe"),
            CreateTempStore(),
            status,
            previewMode: true,
            initialPreferences: new UiPreferences());

    internal static UiPreferencesStore CreateTempStore()
    {
        string path = Path.Combine(Path.GetTempPath(), $"chargepilot-ui-test-{Guid.NewGuid():N}", "ui-preferences.json");
        return new UiPreferencesStore(path);
    }

    internal static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LenovoChargePilot.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root was not found.");
    }
}
