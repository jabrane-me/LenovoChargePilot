using ChargePilot.App;
using ChargePilot.Core;
using Xunit;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;

namespace ChargePilot.App.Tests;

public sealed class SettingsAndPlacementTests
{
    [Fact]
    public void SettingsViewModelPreservesLiveUserZeroBoostStartAndZeroStopLeadConfig()
    {
        GuardianSettings liveUserConfig = GuardianSettings.Defaults with
        {
            GuardianEnabled = true,
            StartWithWindows = false,
            PreventSleepWhileBoostCharging = true,
            TargetPercentage = 85,
            BoostStartPercentage = 0,
            StopLeadPercentage = 0,
            RechargeHysteresisPercentage = 5,
            RapidBoostEnabled = true,
            HighTargetAcknowledged = false,
            DangerThresholdPercentage = 90,
        };

        AgentStatusSnapshot status = PreviewScenarios.Create("rapid") with { Settings = liveUserConfig };
        var settingsVm = new SettingsViewModel(UiBoundaryTests.CreatePreviewViewModel(status));

        Assert.False(settingsVm.HasChanges);
        Assert.False(settingsVm.HasValidationErrors);
        Assert.Equal(85, settingsVm.TargetPercentage);
        Assert.Equal(0, settingsVm.BoostStartPercentage);
        Assert.Equal(0, settingsVm.StopLeadPercentage);
        Assert.Equal(85, settingsVm.PreviewSecureTrigger);
        Assert.Equal(80, settingsVm.PreviewResumeTrigger);
        Assert.True(settingsVm.PreventSleepWhileBoostCharging);
        Assert.Equal(liveUserConfig, settingsVm.BuildGuardianSettings());
        settingsVm.Detach();
    }

    [Fact]
    public void SettingsViewModelTracksDirtyStateAndEnforcesHighTargetAcknowledgementGate()
    {
        var settingsVm = new SettingsViewModel(UiBoundaryTests.CreatePreviewViewModel(PreviewScenarios.Create("hold")));
        Assert.False(settingsVm.HasChanges);
        Assert.False(settingsVm.CanSave);

        // Changing StartWithWindows or Boost preference MUST trigger HasChanges immediately!
        settingsVm.StartWithWindows = !settingsVm.StartWithWindows;
        Assert.True(settingsVm.HasChanges);
        Assert.True(settingsVm.CanSave);

        // Target 90% -> elevated warning, still valid without acknowledgement.
        settingsVm.TargetPercentage = 90;
        Assert.True(settingsVm.ShowElevatedTargetWarning);
        Assert.False(settingsVm.RequiresHighTargetAcknowledgement);
        Assert.False(settingsVm.HasValidationErrors);

        // Target 96% -> requires explicit HighTargetAcknowledged checkbox!
        settingsVm.TargetPercentage = 96;
        Assert.True(settingsVm.RequiresHighTargetAcknowledgement);
        Assert.True(settingsVm.HasValidationErrors);
        Assert.False(settingsVm.CanSave);

        settingsVm.HighTargetAcknowledged = true;
        Assert.False(settingsVm.HasValidationErrors);
        Assert.True(settingsVm.CanSave);

        // Dropping back below 95% automatically clears HighTargetAcknowledged.
        settingsVm.TargetPercentage = 80;
        Assert.False(settingsVm.HighTargetAcknowledged);
        Assert.False(settingsVm.RequiresHighTargetAcknowledgement);

        // Advanced fields also mark dirty state.
        settingsVm.NearTargetPollMs = 4000;
        Assert.True(settingsVm.HasAgentSettingChanges);
        settingsVm.Detach();
    }

    [Fact]
    public void WindowPlacementServiceAnchorsCorrectlyOnMixedDpiSecondaryMonitor()
    {
        // Primary monitor at 150% (0..1920), secondary monitor to the right at 100% (1920..3840).
        MonitorWorkArea secondary100 = new(
            WorkAreaPhysicalPx: new WpfRect(1920, 0, 1920, 1040),
            MonitorBoundsPhysicalPx: new WpfRect(1920, 0, 1920, 1080),
            DpiScaleX: 1.0,
            DpiScaleY: 1.0);

        (int leftPx, int topPx) = WindowPlacementService.CalculatePopupPhysicalPosition(
            anchorPhysicalPx: new WpfPoint(3700, 1060),
            monitor: secondary100,
            popupWidthDip: 424,
            popupHeightDip: 620);

        Assert.InRange(leftPx, 1930, 3840 - 424 - 10);
        Assert.InRange(topPx, 10, 1040 - 620 - 10);

        // Primary monitor at 150% with taskbar at top edge.
        MonitorWorkArea primary150TopTaskbar = new(
            WorkAreaPhysicalPx: new WpfRect(0, 60, 1920, 1020),
            MonitorBoundsPhysicalPx: new WpfRect(0, 0, 1920, 1080),
            DpiScaleX: 1.5,
            DpiScaleY: 1.5);

        (int topLeftPx, int topTopPx) = WindowPlacementService.CalculatePopupPhysicalPosition(
            anchorPhysicalPx: new WpfPoint(1750, 30),
            monitor: primary150TopTaskbar,
            popupWidthDip: 424,
            popupHeightDip: 620);

        Assert.True(topTopPx >= 60);
        Assert.True(topLeftPx + (424 * 1.5) <= 1920);
    }

    [Fact]
    public void WindowPlacementServiceClampsOffScreenWidgetBackIntoActiveWorkArea()
    {
        IReadOnlyList<WpfRect> monitors = new[] { new WpfRect(0, 0, 1280, 688) };
        WpfPoint clamped = WindowPlacementService.ClampBoundsToWorkArea(
            left: 2600,
            top: -500,
            width: 346,
            height: 192,
            workAreas: monitors);

        Assert.InRange(clamped.X, 12, 1280 - 346 - 12);
        Assert.InRange(clamped.Y, 12, 688 - 192 - 12);
    }

    [Theory]
    [InlineData(620, 688, 620)]
    [InlineData(900, 688, 672)]
    [InlineData(260, 688, 300)]
    public void ResponsiveHeightPolicyFits1080p150DpiWithoutClipping(
        double desiredHeight,
        double workAreaHeight,
        double expectedHeight)
    {
        Assert.Equal(expectedHeight, MainWindow.CapHeightToWorkArea(desiredHeight, workAreaHeight));
    }

    [Fact]
    public void SingleInstanceBridgeSignalsExistingInstanceWhenRequested()
    {
        string scope = $"test-{Guid.NewGuid():N}";
        Assert.True(SingleInstanceBridge.TryAcquire(out SingleInstanceBridge? primary, signalExistingOnDuplicate: false, customScope: scope));
        Assert.NotNull(primary);
        try
        {
            using var activated = new ManualResetEventSlim(false);
            primary!.StartListening(() => activated.Set());

            // Startup duplicate must NOT wake existing popup.
            Assert.False(SingleInstanceBridge.TryAcquire(out SingleInstanceBridge? dupStartup, signalExistingOnDuplicate: false, customScope: scope));
            Assert.Null(dupStartup);
            Assert.False(activated.Wait(TimeSpan.FromMilliseconds(150)));

            // Manual duplicate MUST wake existing popup.
            Assert.False(SingleInstanceBridge.TryAcquire(out SingleInstanceBridge? dupManual, signalExistingOnDuplicate: true, customScope: scope));
            Assert.Null(dupManual);
            Assert.True(activated.Wait(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            primary!.Dispose();
        }
    }
}
