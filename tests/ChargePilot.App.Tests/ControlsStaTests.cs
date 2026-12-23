using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using ChargePilot.App;
using ChargePilot.Core;
using Xunit;
using WpfButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;

namespace ChargePilot.App.Tests;

public sealed class ControlsStaTests
{
    [Fact]
    public void BatteryRingProducesFullCircleGeometryAt100PercentAndNullAtZeroOrUnknown()
    {
        RunInSta(() =>
        {
            WpfPoint center = new(60, 60);
            Assert.Null(BatteryRing.BuildProgressGeometry(center, 50, null));
            Assert.Null(BatteryRing.BuildProgressGeometry(center, 50, 0));

            Geometry? half = BatteryRing.BuildProgressGeometry(center, 50, 50);
            Assert.NotNull(half);
            Assert.False(half!.Bounds.IsEmpty);

            Geometry? full = BatteryRing.BuildProgressGeometry(center, 50, 100);
            Assert.NotNull(full);
            Assert.IsType<EllipseGeometry>(full);
            Assert.True(full!.Bounds.Width >= 99.0);
            Assert.True(full.Bounds.Height >= 99.0);
        });
    }

    [Theory]
    [InlineData(0, 0d)]
    [InlineData(50, 0.5d)]
    [InlineData(100, 1d)]
    [InlineData(-15, 0d)]
    [InlineData(120, 1d)]
    public void SmartChargeRailScaleClampsTrueZeroToOneFraction(int percentage, double expected)
    {
        Assert.Equal(expected, SmartChargeRail.PercentageToFraction(percentage), precision: 6);
    }

    [Theory]
    [InlineData(null, 60, 75, 79, 80, true, SemanticTone.Warning)]
    [InlineData(80, 60, 75, 79, 80, true, SemanticTone.Success)]
    [InlineData(85, 0, 80, 85, 85, true, SemanticTone.Rapid)]
    [InlineData(100, 60, 70, 74, 75, true, SemanticTone.Success)]
    [InlineData(81, 60, 75, 79, 80, true, SemanticTone.Danger)]
    [InlineData(79, 76, 78, 79, 80, false, SemanticTone.Warning)]
    public void SmartChargeRailMeasuresAndRendersEdgeCasesWithoutThrowing(
        int? current,
        int boostStart,
        int resume,
        int secure,
        int target,
        bool guardianEnabled,
        SemanticTone tone)
    {
        RunInSta(() =>
        {
            var rail = new SmartChargeRail
            {
                Current = current,
                BoostStart = boostStart,
                Resume = resume,
                Secure = secure,
                Target = target,
                GuardianEnabled = guardianEnabled,
                StateTone = tone,
            };

            rail.Measure(new WpfSize(376, 120));
            rail.Arrange(new System.Windows.Rect(0, 0, 376, 102));

            var visual = new DrawingVisual();
            using (DrawingContext ctx = visual.RenderOpen())
            {
                var brush = new VisualBrush(rail);
                ctx.DrawRectangle(brush, null, new System.Windows.Rect(0, 0, 376, 102));
            }

            Assert.True(rail.DesiredSize.Height > 0);
        });
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(0, true)]
    [InlineData(25, true)]
    [InlineData(50, true)]
    [InlineData(100, false)]
    public void BatteryHeroIconMeasuresAndRendersAcrossAllLevels(int? current, bool charging)
    {
        RunInSta(() =>
        {
            var icon = new BatteryHeroIcon
            {
                Current = current,
                ShowChargeIndicator = charging,
            };

            icon.Measure(new WpfSize(126, 60));
            icon.Arrange(new System.Windows.Rect(0, 0, 126, 60));
            Assert.Equal(92, icon.DesiredSize.Width);
            Assert.Equal(46, icon.DesiredSize.Height);
        });
    }

    [Fact]
    public void WidgetViewModelReflectsTruthfulModePowerAndGuardianChanges()
    {
        MainViewModel rapidVm = UiBoundaryTests.CreatePreviewViewModel(PreviewScenarios.Create("rapid"));
        var rapidWidget = new WidgetViewModel(rapidVm);
        Assert.Equal(72, rapidWidget.BatteryValue);
        Assert.Equal(SemanticTone.Rapid, rapidWidget.StateTone);
        Assert.Equal("Rapid", rapidWidget.ModeRowLabel);
        Assert.Equal(SemanticTone.Rapid, rapidWidget.ModeRowTone);
        Assert.True(rapidWidget.IsChargingOrBoosting);
        rapidWidget.Detach();

        MainViewModel offVm = UiBoundaryTests.CreatePreviewViewModel(PreviewScenarios.Create("guardian-off"));
        var offWidget = new WidgetViewModel(offVm);
        Assert.Equal(SemanticTone.Warning, offWidget.StateTone);
        Assert.Equal("Guardian Paused", offWidget.GuardianRowLabel);
        Assert.Equal(SemanticTone.Warning, offWidget.GuardianRowTone);
        Assert.Equal("Normal", offWidget.ModeRowLabel);
        Assert.Equal(SemanticTone.Accent, offWidget.ModeRowTone);
        offWidget.Detach();
    }

    [Fact]
    public void MainViewModelInlineConfirmationCancelsCleanlyWithoutExecutingAction()
    {
        MainViewModel viewModel = UiBoundaryTests.CreatePreviewViewModel(PreviewScenarios.Create("guardian-off"));
        bool executed = false;

        viewModel.RequestInlineConfirmation(
            "Enable Guardian?",
            "Test detail",
            "Enable",
            SemanticTone.Success,
            () =>
            {
                executed = true;
                return Task.CompletedTask;
            });

        Assert.True(viewModel.HasPendingConfirmation);
        viewModel.CancelInlineConfirmation();
        Assert.False(viewModel.HasPendingConfirmation);
        Assert.False(executed);
    }

    [Fact]
    public void OnboardingDontShowAgainSemanticsMatchCheckboxState()
    {
        RunInSta(() =>
        {
            EnsureWpfResources();

            // Unchecked -> must NOT mark onboarding completed.
            MainViewModel vmUnchecked = UiBoundaryTests.CreatePreviewViewModel(PreviewScenarios.Create("hold"));
            var w1 = new OnboardingWindow(vmUnchecked) { DontShowAgainChecked = false };
            w1.CompleteAndClose();
            Assert.False(vmUnchecked.OnboardingCompleted);

            // Checked -> MUST mark onboarding completed.
            MainViewModel vmChecked = UiBoundaryTests.CreatePreviewViewModel(PreviewScenarios.Create("hold"));
            var w2 = new OnboardingWindow(vmChecked) { DontShowAgainChecked = true };
            w2.CompleteAndClose();
            Assert.True(vmChecked.OnboardingCompleted);
        });
    }

    [Fact]
    public void MainWindowAndSettingsToggleClicksPreserveOneWayBindings()
    {
        RunInSta(() =>
        {
            EnsureWpfResources();

            MainViewModel vm = UiBoundaryTests.CreatePreviewViewModel(PreviewScenarios.Create("guardian-off"));
            var mainWindow = new MainWindow(vm);
            var guardianSwitch = (ToggleButton)mainWindow.FindName("GuardianSwitch");
            var standardSegment = (ToggleButton)mainWindow.FindName("StandardSegment");
            var rapidSegment = (ToggleButton)mainWindow.FindName("RapidSegment");

            Assert.NotNull(BindingOperations.GetBindingExpression(guardianSwitch, ToggleButton.IsCheckedProperty));
            Assert.NotNull(BindingOperations.GetBindingExpression(standardSegment, ToggleButton.IsCheckedProperty));
            Assert.NotNull(BindingOperations.GetBindingExpression(rapidSegment, ToggleButton.IsCheckedProperty));

            // Clicking GuardianSwitch opens inline confirmation and reverts toggle via SetCurrentValue without breaking the binding.
            guardianSwitch.RaiseEvent(new RoutedEventArgs(WpfButtonBase.ClickEvent));
            Assert.True(vm.HasPendingConfirmation);
            Assert.False(guardianSwitch.IsChecked);
            Assert.NotNull(BindingOperations.GetBindingExpression(guardianSwitch, ToggleButton.IsCheckedProperty));

            vm.CancelInlineConfirmation();

            // Clicking RapidSegment when Guardian is off applies immediately (in preview mode) and binding stays alive.
            rapidSegment.RaiseEvent(new RoutedEventArgs(WpfButtonBase.ClickEvent));
            Assert.NotNull(BindingOperations.GetBindingExpression(standardSegment, ToggleButton.IsCheckedProperty));
            Assert.NotNull(BindingOperations.GetBindingExpression(rapidSegment, ToggleButton.IsCheckedProperty));

            var settingsWindow = new SettingsWindow(vm);
            var settingsGuardian = (ToggleButton)settingsWindow.FindName("GuardianSettingToggle");
            Assert.NotNull(BindingOperations.GetBindingExpression(settingsGuardian, ToggleButton.IsCheckedProperty));
            settingsGuardian.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            settingsGuardian.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            Assert.NotNull(BindingOperations.GetBindingExpression(settingsGuardian, ToggleButton.IsCheckedProperty));
            settingsWindow.ViewModel.Detach();
        });
    }

    [Fact]
    public void SettingsCommitImmediateGuardianChangeDoesNotLeaveDirtyState()
    {
        MainViewModel vm = UiBoundaryTests.CreatePreviewViewModel(PreviewScenarios.Create("hold"));
        var settingsVm = new SettingsViewModel(vm);
        Assert.False(settingsVm.HasChanges);
        Assert.True(settingsVm.GuardianEnabled);

        settingsVm.CommitImmediateGuardianChange(false);
        Assert.False(settingsVm.GuardianEnabled);
        Assert.False(settingsVm.HasChanges);

        settingsVm.CommitImmediateGuardianChange(true);
        Assert.True(settingsVm.GuardianEnabled);
        Assert.False(settingsVm.HasChanges);
        settingsVm.Detach();
    }

    [Fact]
    public async Task QuickSetTargetNoOpsWhenTargetMatchesCurrentSetting()
    {
        MainViewModel vm = UiBoundaryTests.CreatePreviewViewModel(PreviewScenarios.Create("hold"));
        vm.IsQuickTargetOpen = true;
        bool result = await vm.QuickSetTargetAsync(vm.Settings.TargetPercentage);
        Assert.True(result);
        Assert.False(vm.IsQuickTargetOpen);
        Assert.False(vm.HasActionFeedback);
    }

    private static void EnsureWpfResources()
    {
        if (System.Windows.Application.Current is null)
        {
            _ = new System.Windows.Application
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown,
            };
        }

        ResourceDictionary resources = System.Windows.Application.Current!.Resources;
        if (resources.Contains("BooleanToVisibilityConverter"))
        {
            return;
        }

        resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();
        resources["InverseBooleanToVisibilityConverter"] = new InverseBooleanToVisibilityConverter();
        resources["InverseBooleanConverter"] = new InverseBooleanConverter();
        resources["StringNotEmptyToVisibilityConverter"] = new StringNotEmptyToVisibilityConverter();
        resources["StateIconKindToGeometryConverter"] = new StateIconKindToGeometryConverter();
        resources["AcStateToIconGeometryConverter"] = new AcStateToIconGeometryConverter();
        resources["StartupToneToIconGeometryConverter"] = new StartupToneToIconGeometryConverter();
        resources["ModeToIconGeometryConverter"] = new ModeToIconGeometryConverter();
        resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/ChargePilot.App;component/Themes/Light.xaml", UriKind.Absolute) });
        resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/ChargePilot.App;component/Themes/Icons.xaml", UriKind.Absolute) });
        resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/ChargePilot.App;component/Themes/Controls.xaml", UriKind.Absolute) });
    }

    private static void RunInSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }
}
