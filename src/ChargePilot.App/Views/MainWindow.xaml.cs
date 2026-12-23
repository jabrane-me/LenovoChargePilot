using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace ChargePilot.App;

public partial class MainWindow : Window
{
    private const double SafeWorkAreaMargin = 16;
    private double? availableWorkAreaHeight;
    private bool suppressDeactivation;

    public event EventHandler? PopupSizeChanged;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        DwmWindowChromeHelper.Attach(this);
        SizeChanged += MainWindow_SizeChanged;
        UpdateMaxHeightConstraint();
    }

    private MainViewModel ViewModel => (MainViewModel)DataContext;

    public void ShowFromTray(Action position)
    {
        ArgumentNullException.ThrowIfNull(position);
        suppressDeactivation = true;
        try
        {
            UpdateMaxHeightConstraint();
            if (!IsVisible)
            {
                if (!ViewModel.ReduceMotion)
                {
                    Opacity = 0;
                }

                Show();
            }

            UpdateLayout();
            position();
            Activate();
            Focus();
            Keyboard.Focus(this);

            if (!ViewModel.ReduceMotion)
            {
                BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(140)))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    });
            }
            else
            {
                BeginAnimation(OpacityProperty, null);
                Opacity = 1;
            }
        }
        finally
        {
            // Keep popup alive through the taskbar/overflow focus handoff turn,
            // then restore normal outside-click dismissal.
            Dispatcher.BeginInvoke(
                DispatcherPriority.Input,
                new Action(() => suppressDeactivation = false));
        }
    }

    public static double CapHeightToWorkArea(
        double desiredHeight,
        double workAreaHeight,
        double minHeight = 300,
        double safeMargin = SafeWorkAreaMargin)
    {
        double maximumHeight = Math.Max(minHeight, workAreaHeight - safeMargin);
        return Math.Min(Math.Max(minHeight, desiredHeight), maximumHeight);
    }

    public void SetAvailableWorkAreaHeight(double workAreaHeight)
    {
        availableWorkAreaHeight = Math.Max(MinHeight + SafeWorkAreaMargin, workAreaHeight);
        UpdateMaxHeightConstraint();
    }

    private void UpdateMaxHeightConstraint()
    {
        double workAreaHeight = availableWorkAreaHeight ?? SystemParameters.WorkArea.Height;
        MaxHeight = Math.Max(MinHeight, workAreaHeight - SafeWorkAreaMargin);
    }

    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsVisible && Math.Abs(e.NewSize.Height - e.PreviousSize.Height) > 0.5)
        {
            PopupSizeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && e.ClickCount == 1)
        {
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // Ignore if mouse button released before DragMove started.
            }
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.CancelInlineConfirmation();
        ViewModel.IsQuickTargetOpen = false;
        Hide();
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (!suppressDeactivation && IsVisible)
        {
            ViewModel.CancelInlineConfirmation();
            ViewModel.IsQuickTargetOpen = false;
            Hide();
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (ViewModel.HasPendingConfirmation)
            {
                ViewModel.CancelInlineConfirmation();
            }
            else if (ViewModel.IsQuickTargetOpen)
            {
                ViewModel.IsQuickTargetOpen = false;
            }
            else
            {
                Hide();
            }

            e.Handled = true;
        }
    }

    private void ToggleQuickTarget_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.CancelInlineConfirmation();
        ViewModel.IsQuickTargetOpen = !ViewModel.IsQuickTargetOpen;
    }

    private async void QuickTargetPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string raw }
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int target))
        {
            try
            {
                await ViewModel.QuickSetTargetAsync(target);
            }
            catch
            {
                // Handled inside ViewModel; prevent unhandled async void crash.
            }
        }
    }

    private void RailInfo_Click(object sender, RoutedEventArgs e)
    {
        RailInfoBar.Visibility = RailInfoBar.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private async void Guardian_Click(object sender, RoutedEventArgs e)
    {
        // Revert WPF ToggleButton's internal toggle via SetCurrentValue so the OneWay binding stays alive!
        bool enable = !ViewModel.IsGuardianOn;
        GuardianSwitch.SetCurrentValue(
            System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
            ViewModel.IsGuardianOn);

        if (enable)
        {
            ViewModel.RequestInlineConfirmation(
                "Enable Guardian automatic control?",
                "Authorizes the Agent to make bounded, directly verified Lenovo mode changes according to your charge plan.",
                "Enable Guardian",
                SemanticTone.Success,
                () => ViewModel.SetGuardianAsync(true));
            return;
        }

        try
        {
            await ViewModel.SetGuardianAsync(false);
        }
        catch
        {
            // Handled inside ViewModel.
        }
    }

    private void ResumeGuardian_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.RequestInlineConfirmation(
            "Resume Guardian automatic control?",
            "Authorizes the Agent to resume bounded, directly verified charging protection.",
            "Resume Guardian",
            SemanticTone.Success,
            () => ViewModel.SetGuardianAsync(true));
    }

    private async void Standard_Click(object sender, RoutedEventArgs e)
    {
        await RequestBoostSelectionAsync(rapid: false);
    }

    private async void Rapid_Click(object sender, RoutedEventArgs e)
    {
        await RequestBoostSelectionAsync(rapid: true);
    }

    private async Task RequestBoostSelectionAsync(bool rapid)
    {
        // Revert WPF ToggleButton's internal toggle via SetCurrentValue so OneWay bindings stay alive!
        StandardSegment.SetCurrentValue(
            System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
            ViewModel.IsStandardSelected);
        RapidSegment.SetCurrentValue(
            System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
            ViewModel.IsRapidSelected);

        if (ViewModel.Settings.RapidBoostEnabled == rapid)
        {
            return;
        }

        if (ViewModel.IsGuardianOn)
        {
            string modeLabel = rapid ? "Rapid" : "Standard";
            ViewModel.RequestInlineConfirmation(
                $"Switch boost preference to {modeLabel}?",
                $"The Agent will apply {modeLabel} for the current charge plan and may transition the Lenovo charging mode.",
                $"Use {modeLabel}",
                rapid ? SemanticTone.Rapid : SemanticTone.Accent,
                () => ViewModel.ApplySettingsAsync(ViewModel.Settings with { RapidBoostEnabled = rapid }));
            return;
        }

        try
        {
            await ViewModel.ApplySettingsAsync(ViewModel.Settings with { RapidBoostEnabled = rapid });
        }
        catch
        {
            // Handled inside ViewModel.
        }
    }

    private void StartupFix_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.RequestInlineConfirmation(
            "Repair Start with Windows?",
            "Creates or repairs ChargePilot's current-user startup task without changing drivers, services, or system power plans.",
            "Repair task",
            SemanticTone.Warning,
            () => ViewModel.SetStartupAsync(true));
    }

    private async void SleepSafely_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.SleepSafelyAsync();
        }
        catch
        {
            // Handled inside ViewModel.
        }
    }

    private async void ClearFault_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.ClearFaultAsync();
        }
        catch
        {
            // Handled inside ViewModel.
        }
    }

    private async void ConfirmInlineConfirm_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.ExecutePendingConfirmationAsync();
        }
        catch
        {
            // Handled inside ViewModel.
        }
    }

    private void CancelInlineConfirm_Click(object sender, RoutedEventArgs e) =>
        ViewModel.CancelInlineConfirmation();

    private void DismissFeedback_Click(object sender, RoutedEventArgs e) =>
        ViewModel.ClearActionFeedback();

    private void Settings_Click(object sender, RoutedEventArgs e) => App.Current.OpenSettings();

    private void Diagnostics_Click(object sender, RoutedEventArgs e) => App.Current.OpenDiagnostics();

    private void Widget_Click(object sender, RoutedEventArgs e) => App.Current.ToggleWidget();

    protected override void OnClosed(EventArgs e)
    {
        SizeChanged -= MainWindow_SizeChanged;
        base.OnClosed(e);
    }
}
