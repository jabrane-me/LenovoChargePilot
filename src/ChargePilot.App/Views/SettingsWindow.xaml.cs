using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using WpfButton = System.Windows.Controls.Button;

namespace ChargePilot.App;

public partial class SettingsWindow : Window
{
    private const double NavigationActivationOffset = 64;
    private const double NavigationTopAllowance = 20;

    // Exact 1:1 visual & navigation order across Sidebar, SectionOrder, and XAML.
    private static readonly string[] SectionOrder =
    {
        nameof(GeneralSection),
        nameof(ChargePlanSection),
        nameof(NotificationsSection),
        nameof(AppearanceSection),
        nameof(AdvancedSection),
        nameof(AboutSection),
    };

    private readonly SettingsViewModel viewModel;
    private readonly Dictionary<string, (FrameworkElement Section, WpfButton Button)> sectionNavigation = new(StringComparer.Ordinal);
    private bool isProgrammaticScroll;
    private bool scrollSpyQueued;
    private string? activeSection;

    public SettingsWindow(MainViewModel mainViewModel)
    {
        viewModel = new SettingsViewModel(mainViewModel);
        InitializeComponent();
        DataContext = viewModel;
        DwmWindowChromeHelper.Attach(this, smallCorners: false, fixMaximizeBounds: true);

        Closing += SettingsWindow_Closing;
        Loaded += SettingsWindow_Loaded;
        Closed += SettingsWindow_Closed;

        sectionNavigation[nameof(GeneralSection)] = (GeneralSection, GeneralNavButton);
        sectionNavigation[nameof(ChargePlanSection)] = (ChargePlanSection, ChargePlanNavButton);
        sectionNavigation[nameof(NotificationsSection)] = (NotificationsSection, NotificationsNavButton);
        sectionNavigation[nameof(AppearanceSection)] = (AppearanceSection, AppearanceNavButton);
        sectionNavigation[nameof(AdvancedSection)] = (AdvancedSection, AdvancedNavButton);
        sectionNavigation[nameof(AboutSection)] = (AboutSection, AboutNavButton);
        SetActiveSection(nameof(GeneralSection));
    }

    public SettingsViewModel ViewModel => viewModel;

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        if (e.LeftButton == MouseButtonState.Pressed)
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

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (viewModel.CanSave)
            {
                Save_Click(this, new RoutedEventArgs());
            }

            e.Handled = true;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void SettingsWindow_Loaded(object sender, RoutedEventArgs e) => QueueActiveSectionUpdate();

    private void Navigate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton { Tag: string targetName }
            || !sectionNavigation.TryGetValue(targetName, out (FrameworkElement Section, WpfButton Button) navigation))
        {
            return;
        }

        if (navigation.Section is Expander expander)
        {
            expander.IsExpanded = true;
        }

        SetActiveSection(targetName);
        Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded,
            new Action(() => NavigateToSection(targetName)));
    }

    private void NavigateToSection(string sectionName)
    {
        if (!IsLoaded || !sectionNavigation.TryGetValue(sectionName, out (FrameworkElement Section, WpfButton Button) navigation))
        {
            return;
        }

        double sectionTop = GetSectionTop(navigation.Section);
        double desiredOffset = Math.Clamp(
            SettingsScroll.VerticalOffset + sectionTop - NavigationTopAllowance,
            0,
            SettingsScroll.ScrollableHeight);

        isProgrammaticScroll = true;
        SettingsScroll.ScrollToVerticalOffset(desiredOffset);
        Dispatcher.BeginInvoke(
            DispatcherPriority.ContextIdle,
            new Action(() =>
            {
                isProgrammaticScroll = false;
                QueueActiveSectionUpdate();
            }));
    }

    private void SettingsScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => QueueActiveSectionUpdate();

    private void QueueActiveSectionUpdate()
    {
        if (scrollSpyQueued)
        {
            return;
        }

        scrollSpyQueued = true;
        Dispatcher.BeginInvoke(
            DispatcherPriority.DataBind,
            new Action(() =>
            {
                scrollSpyQueued = false;
                if (!IsLoaded || isProgrammaticScroll)
                {
                    return;
                }

                UpdateActiveSectionFromScroll();
            }));
    }

    private void UpdateActiveSectionFromScroll()
    {
        if (sectionNavigation.Count == 0)
        {
            return;
        }

        string selected = nameof(GeneralSection);
        foreach (string sectionName in SectionOrder)
        {
            if (sectionNavigation.TryGetValue(sectionName, out (FrameworkElement Section, WpfButton Button) navigation)
                && GetSectionTop(navigation.Section) <= NavigationActivationOffset)
            {
                selected = sectionName;
            }
        }

        if (SettingsScroll.ScrollableHeight > 0 && SettingsScroll.VerticalOffset >= SettingsScroll.ScrollableHeight - 2)
        {
            selected = nameof(AboutSection);
        }

        SetActiveSection(selected);
    }

    private double GetSectionTop(FrameworkElement section)
    {
        try
        {
            return section.TransformToAncestor(SettingsScroll).Transform(new System.Windows.Point(0, 0)).Y;
        }
        catch (InvalidOperationException)
        {
            return double.MaxValue;
        }
    }

    private void SetActiveSection(string sectionName)
    {
        if (string.Equals(activeSection, sectionName, StringComparison.Ordinal))
        {
            return;
        }

        activeSection = sectionName;
        foreach (KeyValuePair<string, (FrameworkElement Section, WpfButton Button)> entry in sectionNavigation)
        {
            entry.Value.Button.Style = (Style)FindResource(
                string.Equals(entry.Key, sectionName, StringComparison.Ordinal)
                    ? "SelectedSettingsNavButton"
                    : "SettingsNavButton");
        }
    }

    private async void GuardianSetting_Click(object sender, RoutedEventArgs e)
    {
        bool requested = !viewModel.GuardianEnabled;
        // Revert via SetCurrentValue so the OneWay IsChecked binding is never destroyed!
        GuardianSettingToggle.SetCurrentValue(
            System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
            viewModel.GuardianEnabled);

        if (requested)
        {
            bool confirmed = ConfirmDialog.ShowConfirm(
                "Enable Guardian automatic control?",
                "Authorizes the Agent to make bounded, directly verified Lenovo mode changes according to your charge plan.",
                confirmLabel: "Enable Guardian",
                cancelLabel: "Cancel",
                tone: SemanticTone.Accent,
                owner: this);
            if (!confirmed)
            {
                return;
            }
        }

        try
        {
            if (await viewModel.MainViewModel.SetGuardianAsync(requested))
            {
                viewModel.CommitImmediateGuardianChange(requested);
            }
            else
            {
                ConfirmDialog.ShowNotice(
                    "Guardian change not applied",
                    viewModel.MainViewModel.LastError ?? "The Agent did not accept the Guardian change.",
                    SemanticTone.Warning,
                    owner: this);
            }
        }
        catch
        {
            // Handled via ViewModel state.
        }
    }

    private async void RepairStartup_Click(object sender, RoutedEventArgs e)
    {
        bool confirmed = ConfirmDialog.ShowConfirm(
            "Repair Start with Windows?",
            "ChargePilot will create or repair its current-user startup tasks without modifying drivers, services, or system power settings.",
            confirmLabel: "Repair task",
            cancelLabel: "Cancel",
            tone: SemanticTone.Warning,
            owner: this);
        if (!confirmed)
        {
            return;
        }

        if (sender is WpfButton button)
        {
            button.IsEnabled = false;
        }

        try
        {
            if (!await viewModel.MainViewModel.SetStartupAsync(true))
            {
                ConfirmDialog.ShowNotice(
                    "Startup repair not applied",
                    viewModel.MainViewModel.LastError ?? "The Agent could not repair the startup task.",
                    SemanticTone.Warning,
                    owner: this);
            }
        }
        finally
        {
            if (sender is WpfButton repairButton)
            {
                repairButton.IsEnabled = true;
            }
        }
    }

    private void ResetChargePlan_Click(object sender, RoutedEventArgs e) => viewModel.ResetChargePlanDefaults();

    private void ResetAdvanced_Click(object sender, RoutedEventArgs e) => viewModel.ResetAdvancedDefaults();

    private void EnableAllNotifications_Click(object sender, RoutedEventArgs e) => viewModel.NotificationPreferences.EnableAll();

    private void DisableAllNotifications_Click(object sender, RoutedEventArgs e) => viewModel.NotificationPreferences.DisableAll();

    private void RestoreNotificationDefaults_Click(object sender, RoutedEventArgs e) =>
        viewModel.NotificationPreferences.RestoreRecommendedDefaults(viewModel.MainViewModel.Preferences);

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool saved = await viewModel.SaveAsync(visible => App.Current.SetWidgetVisible(visible));
            if (saved)
            {
                Close();
            }
        }
        catch
        {
            // Save error surfaced inline in footer.
        }
    }

    private void SettingsWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (viewModel.IsSaving)
        {
            e.Cancel = true;
            return;
        }

        if (!viewModel.HasChanges)
        {
            return;
        }

        bool discard = ConfirmDialog.ShowConfirm(
            "Discard unsaved changes?",
            "You have unsaved changes in Settings. Closing will discard them and revert any theme preview.",
            confirmLabel: "Discard changes",
            cancelLabel: "Keep editing",
            tone: SemanticTone.Warning,
            isDestructive: true,
            owner: this);
        if (!discard)
        {
            e.Cancel = true;
            return;
        }

        viewModel.RevertLiveThemePreview();
    }

    private void SettingsWindow_Closed(object? sender, EventArgs e)
    {
        Loaded -= SettingsWindow_Loaded;
        Closed -= SettingsWindow_Closed;
        Closing -= SettingsWindow_Closing;
        SettingsScroll.ScrollChanged -= SettingsScroll_ScrollChanged;
        sectionNavigation.Clear();
        viewModel.Detach();
    }

    private void OpenInstallationFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(viewModel.InstallationPath);

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(viewModel.UserDataPath);

    private async void CopyVersion_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(viewModel.BuildVersionInformation());
            await viewModel.ShowCopiedVersionFeedbackAsync();
        }
        catch
        {
            // Clipboard contention must not interrupt settings.
        }
    }

    private static void OpenFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{path}\"",
                UseShellExecute = true,
            });
        }
        catch
        {
            // Explorer availability is outside the settings workflow.
        }
    }
}
