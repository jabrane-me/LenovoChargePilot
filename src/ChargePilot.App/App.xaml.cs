using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using ChargePilot.Client;
using ChargePilot.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace ChargePilot.App;

public partial class App : System.Windows.Application
{
    private const int UiStatusRefreshSeconds = 2;

    private UiPreferencesStore preferencesStore = new();
    private TrayController? trayController;
    private ToastManager? toastManager;
    private DispatcherTimer? refreshTimer;
    private MainWindow? mainWindow;
    private WidgetWindow? widgetWindow;
    private SettingsWindow? settingsWindow;
    private DiagnosticsWindow? diagnosticsWindow;
    private OnboardingWindow? onboardingWindow;
    private MainViewModel? viewModel;
    private readonly NotificationPolicy notificationPolicy = new();
    private SingleInstanceBridge? singleInstanceBridge;
    private AgentStatusSnapshot? lastNotificationStatus;
    private Drawing.Point? trayAnchorScreenPoint;
    private string? customDataRoot;
    private bool isExiting;
    private bool exitInProgress;
    private bool isPreview;
    private bool isStartupLaunch;
    private bool hasObservedConnection;
    private bool isPositioningMainWindow;
    private int refreshInFlight;
    private double previewScale = 1;

    public static new App Current => (App)System.Windows.Application.Current;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += App_DispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;

        isPreview = e.Args.Any(argument => argument.StartsWith("--preview", StringComparison.OrdinalIgnoreCase));
        string? capturePath = ReadArgument(e.Args, "--capture");
        bool isCaptureMode = !string.IsNullOrWhiteSpace(capturePath);
        isStartupLaunch = HasArgument(e.Args, "--startup");
        bool showPopup = HasArgument(e.Args, "--show-popup");
        string? previewName = ReadArgument(e.Args, "--preview") ?? (isPreview ? "hold" : null);
        string surface = ReadArgument(e.Args, "--surface") ?? "main";
        bool technicalDetails = HasArgument(e.Args, "--technical");
        customDataRoot = ReadArgument(e.Args, "--data-root");

        previewScale = double.TryParse(
            ReadArgument(e.Args, "--scale"),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out double parsedScale)
            ? Math.Clamp(parsedScale, 1d, 2d)
            : 1d;

        double? previewWorkAreaHeight = double.TryParse(
            ReadArgument(e.Args, "--workarea-height"),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out double parsedWorkAreaHeight)
            ? Math.Max(316d, parsedWorkAreaHeight)
            : null;

        // Preview and capture runs bypass the single-instance mutex so visual QA never
        // collides with a live tray instance. Duplicate manual launches activate the
        // running popup; duplicate --startup launches exit silently.
        if (!isPreview && !isCaptureMode)
        {
            if (!SingleInstanceBridge.TryAcquire(
                    out singleInstanceBridge,
                    signalExistingOnDuplicate: !isStartupLaunch))
            {
                Shutdown();
                return;
            }

            singleInstanceBridge!.StartListening(() =>
                _ = Dispatcher.BeginInvoke(ShowMainWindow));
        }

        preferencesStore = UiPreferencesStore.FromDataRoot(customDataRoot);
        UiPreferences preferences = preferencesStore.Load();

        ThemeMode theme = Enum.TryParse(ReadArgument(e.Args, "--theme"), true, out ThemeMode requestedTheme)
            ? requestedTheme
            : preferences.Theme;
        ThemeManager.Apply(theme);
        if (!isPreview && !isCaptureMode)
        {
            ThemeManager.StartSystemTracking();
            ThemeManager.ThemeChanged += ThemeManager_ThemeChanged;
        }

        AgentStatusSnapshot? previewStatus = isPreview && !string.Equals(previewName, "disconnected", StringComparison.OrdinalIgnoreCase)
            ? PreviewScenarios.Create(previewName ?? "hold")
            : null;

        viewModel = new MainViewModel(
            new ChargePilotAgentClient(),
            preferencesStore,
            previewStatus,
            isPreview,
            initialPreferences: preferences);
        viewModel.StatusChanged += ViewModel_StatusChanged;
        viewModel.ConnectionChanged += ViewModel_ConnectionChanged;

        toastManager = new ToastManager(
            reduceMotionProvider: () => viewModel?.ReduceMotion == true,
            onActionRequested: HandleToastAction);

        Window? surfaceWindow = surface.ToLowerInvariant() switch
        {
            "settings" => new SettingsWindow(viewModel),
            "diagnostics" => new DiagnosticsWindow(viewModel),
            "onboarding" => new OnboardingWindow(viewModel),
            "widget" => new WidgetWindow(viewModel),
            "toast" => new ToastWindow(CreatePreviewNotification(previewName ?? "hold"), reduceMotion: true),
            _ when isPreview || showPopup || isCaptureMode => EnsureMainWindow(),
            _ => null,
        };

        if (isPreview && previewWorkAreaHeight is double height && mainWindow is not null)
        {
            mainWindow.SetAvailableWorkAreaHeight(height);
        }

        if (surfaceWindow is DiagnosticsWindow diagWindow)
        {
            diagWindow.TechnicalDetailsExpanded = technicalDetails;
        }

        if (!isPreview && !isCaptureMode)
        {
            CreateTrayController();
            refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(UiStatusRefreshSeconds) };
            refreshTimer.Tick += RefreshTimer_Tick;
            refreshTimer.Start();
            _ = RefreshInitialStatusAsync(viewModel);

            if (preferences.WidgetVisible)
            {
                SetWidgetVisible(true);
            }
        }

        if (isCaptureMode && surfaceWindow is not null)
        {
            surfaceWindow.ContentRendered += async (_, _) =>
            {
                await Task.Delay(200);
                await Dispatcher.InvokeAsync(
                    () => CaptureAndExit(surfaceWindow, capturePath!),
                    DispatcherPriority.ApplicationIdle);
            };
        }

        if (surfaceWindow is not null)
        {
            surfaceWindow.Show();
            if (isPreview || showPopup)
            {
                surfaceWindow.Activate();
            }
        }

        if (!isPreview && !isCaptureMode)
        {
            ShowNotification(
                new NotificationContent(
                    NotificationKind.AppStarted,
                    "ChargePilot started",
                    "Running quietly in the notification area",
                    NotificationSeverity.Informational),
                startupEvent: true);

            // Show onboarding once on first interactive manual launch (never during --startup).
            if (!isStartupLaunch && !preferences.OnboardingCompleted)
            {
                OpenOnboarding();
            }
        }
    }

    public void ShowMainWindow()
    {
        EnsureMainWindow().ShowFromTray(PositionMainWindow);
    }

    public void ToggleMainWindow(Drawing.Point? anchorPoint = null)
    {
        if (anchorPoint is Drawing.Point point)
        {
            trayAnchorScreenPoint = point;
        }

        if (mainWindow?.IsVisible == true)
        {
            mainWindow.Hide();
            return;
        }

        ShowMainWindow();
    }

    public void ToggleWidget()
    {
        SetWidgetVisible(widgetWindow is null || !widgetWindow.IsVisible);
    }

    public void SetWidgetVisible(bool visible)
    {
        if (viewModel is null)
        {
            return;
        }

        if (visible)
        {
            if (widgetWindow is null)
            {
                widgetWindow = new WidgetWindow(viewModel);
                widgetWindow.Closed += WidgetWindow_Closed;
            }

            viewModel.SetWidgetVisible(true);
            if (!widgetWindow.IsVisible)
            {
                widgetWindow.Show();
            }
        }
        else
        {
            if (widgetWindow is not null && widgetWindow.IsVisible)
            {
                widgetWindow.Hide();
            }

            viewModel.SetWidgetVisible(false);
        }

        trayController?.Update(viewModel);
    }

    public void OpenSettings()
    {
        if (viewModel is null)
        {
            return;
        }

        mainWindow?.Hide();
        if (settingsWindow is not null)
        {
            RestoreAndActivate(settingsWindow);
            return;
        }

        settingsWindow = new SettingsWindow(viewModel);
        settingsWindow.Closed += SettingsWindow_Closed;
        settingsWindow.Show();
        settingsWindow.Activate();
    }

    public void OpenDiagnostics()
    {
        if (viewModel is null)
        {
            return;
        }

        mainWindow?.Hide();
        if (diagnosticsWindow is not null)
        {
            RestoreAndActivate(diagnosticsWindow);
            return;
        }

        diagnosticsWindow = new DiagnosticsWindow(viewModel);
        diagnosticsWindow.Closed += DiagnosticsWindow_Closed;
        diagnosticsWindow.Show();
        diagnosticsWindow.Activate();
    }

    public void OpenOnboarding()
    {
        if (viewModel is null)
        {
            return;
        }

        mainWindow?.Hide();
        if (onboardingWindow is not null)
        {
            RestoreAndActivate(onboardingWindow);
            return;
        }

        onboardingWindow = new OnboardingWindow(viewModel);
        onboardingWindow.Closed += OnboardingWindow_Closed;
        onboardingWindow.Show();
        onboardingWindow.Activate();
    }

    private static void RestoreAndActivate(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Show();
        window.Activate();
    }

    private MainWindow EnsureMainWindow()
    {
        if (mainWindow is not null)
        {
            return mainWindow;
        }

        if (viewModel is null)
        {
            throw new InvalidOperationException("The tray client view model is not initialized.");
        }

        mainWindow = new MainWindow(viewModel);
        mainWindow.PopupSizeChanged += MainWindow_PopupSizeChanged;
        mainWindow.Closing += MainWindow_Closing;
        mainWindow.Closed += MainWindow_Closed;
        return mainWindow;
    }

    private void MainWindow_PopupSizeChanged(object? sender, EventArgs e)
    {
        if (isPreview || mainWindow is null || !mainWindow.IsVisible || isPositioningMainWindow)
        {
            return;
        }

        PositionMainWindow();
    }

    private void PositionMainWindow()
    {
        if (mainWindow is null || isPositioningMainWindow)
        {
            return;
        }

        isPositioningMainWindow = true;
        try
        {
            Drawing.Point anchor = trayAnchorScreenPoint
                ?? trayController?.LastAnchorScreenPoint
                ?? Forms.Cursor.Position;
            MonitorWorkArea monitor = WindowPlacementService.GetMonitorForPhysicalPoint(anchor.X, anchor.Y);
            mainWindow.SetAvailableWorkAreaHeight(monitor.WorkAreaHeightDip);
            WindowPlacementService.PositionPopupForAnchor(mainWindow, anchor);
        }
        finally
        {
            isPositioningMainWindow = false;
        }
    }

    private void CreateTrayController()
    {
        if (viewModel is null)
        {
            return;
        }

        trayController = new TrayController(
            isPopupVisible: () => mainWindow?.IsVisible == true,
            onPrimaryToggle: anchor => ToggleMainWindow(anchor),
            onHidePopup: () => mainWindow?.Hide(),
            onOpenPopup: ShowMainWindow,
            onSleepSafely: () => viewModel.SleepSafelyAsync(),
            onToggleGuardian: () => viewModel.SetGuardianAsync(!viewModel.IsGuardianOn),
            onClearFault: () => viewModel.ClearFaultAsync(),
            onOpenSettings: OpenSettings,
            onOpenDiagnostics: OpenDiagnostics,
            onToggleWidget: ToggleWidget,
            onOpenOnboarding: OpenOnboarding,
            onExit: () => _ = ExitAppAsync());

        trayController.Update(viewModel);
    }

    private void ThemeManager_ThemeChanged(object? sender, bool isDark)
    {
        viewModel?.NotifyThemeChanged();
        trayController?.RefreshVisualPolarity(viewModel);
    }

    private void ViewModel_StatusChanged(object? sender, AgentStatusSnapshot status)
    {
        bool isInitialStatus = lastNotificationStatus is null;
        AgentStatusSnapshot? previousStatus = lastNotificationStatus;
        lastNotificationStatus = status;

        if (viewModel is not null)
        {
            trayController?.Update(viewModel);
        }

        if (!isInitialStatus)
        {
            ShowNotification(NotificationCatalog.Build(previousStatus, status));
        }
    }

    private void ViewModel_ConnectionChanged(object? sender, bool connected)
    {
        bool isInitialConnection = !hasObservedConnection;
        hasObservedConnection = true;
        if (viewModel is not null)
        {
            trayController?.Update(viewModel);
        }

        NotificationContent content = connected
            ? new(
                isInitialConnection ? NotificationKind.AgentConnected : NotificationKind.AgentReconnected,
                isInitialConnection ? "Agent connected" : "Agent reconnected",
                ConnectionContext("Status current"),
                NotificationSeverity.Informational)
            : new(
                NotificationKind.AgentUnavailable,
                "Agent disconnected",
                ConnectionContext("Status may be stale"),
                NotificationSeverity.Warning,
                "Open");
        ShowNotification(content, initialConnection: isInitialConnection);

        if (connected && isInitialConnection)
        {
            // Startup handoff finished; future launches/events are runtime events.
            isStartupLaunch = false;
        }
    }

    private void ShowNotification(NotificationContent? content, bool startupEvent = false, bool initialConnection = false)
    {
        if (content is null || toastManager is null || isPreview)
        {
            return;
        }

        UiPreferences preferences = viewModel?.Preferences ?? new UiPreferences();
        if (!notificationPolicy.TryAccept(
                content,
                preferences,
                startupContext: startupEvent || isStartupLaunch,
                initialConnection: initialConnection,
                now: DateTimeOffset.UtcNow))
        {
            return;
        }

        toastManager.Show(content);
    }

    private async void HandleToastAction(NotificationContent content)
    {
        if (viewModel is null)
        {
            return;
        }

        try
        {
            switch (content.ActionLabel)
            {
                case "Open":
                    ShowMainWindow();
                    break;
                case "Open diagnostics":
                    OpenDiagnostics();
                    break;
                case "Fix":
                    OpenSettings();
                    break;
                case "Resume":
                    bool confirmed = ConfirmDialog.ShowConfirm(
                        "Resume automatic control?",
                        "Guardian On authorizes the Agent to resume bounded, directly verified automatic charge control.",
                        confirmLabel: "Resume Guardian",
                        cancelLabel: "Cancel",
                        tone: SemanticTone.Accent);
                    if (confirmed)
                    {
                        await viewModel.SetGuardianAsync(true);
                    }

                    break;
            }
        }
        catch
        {
            // Toast action errors must never crash the tray host.
        }
    }

    private async void RefreshTimer_Tick(object? sender, EventArgs e)
    {
        if (viewModel is null || Interlocked.Exchange(ref refreshInFlight, 1) != 0)
        {
            return;
        }

        try
        {
            await viewModel.RefreshAsync();
        }
        catch
        {
            // Keep polling loop resilient; ViewModel exposes connection errors cleanly.
        }
        finally
        {
            Volatile.Write(ref refreshInFlight, 0);
        }
    }

    private async Task RefreshInitialStatusAsync(MainViewModel model)
    {
        await Task.Yield();
        if (Interlocked.Exchange(ref refreshInFlight, 1) != 0)
        {
            return;
        }

        try
        {
            await model.RefreshAsync();
            if (!model.IsConnected)
            {
                string executable = Path.Combine(AppContext.BaseDirectory, "ChargePilot.Engine.exe");
                if (File.Exists(executable))
                {
                    try
                    {
                        string supervisorArgs = string.IsNullOrWhiteSpace(customDataRoot)
                            ? "--supervise"
                            : $"--supervise --data-root \"{customDataRoot}\"";
                        using var process = Process.Start(new ProcessStartInfo
                        {
                            FileName = executable,
                            Arguments = supervisorArgs,
                            WorkingDirectory = AppContext.BaseDirectory,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                        });

                        // Bounded readiness backoff while supervisor spawns Agent & binds IPC pipe.
                        for (int attempt = 0; attempt < 5 && !model.IsConnected && !isExiting; attempt++)
                        {
                            await Task.Delay(300);
                            await model.RefreshAsync();
                        }
                    }
                    catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
                    {
                        // Normal status refresh surfaces Agent unavailability cleanly.
                    }
                }
            }
        }
        catch
        {
            // Startup probe errors never crash the UI.
        }
        finally
        {
            Volatile.Write(ref refreshInFlight, 0);
        }
    }

    private async Task ExitAppAsync()
    {
        if (exitInProgress)
        {
            return;
        }

        exitInProgress = true;
        refreshTimer?.Stop();
        try
        {
            ChargePilotAgentClient exitClient = viewModel?.Client ?? new ChargePilotAgentClient();

            // 1. Short reachability probe (2.5s) so a dead Agent NEVER stalls Exit for 20s!
            bool agentReachable;
            try
            {
                AgentResponse ping = await exitClient.PingAsync(TimeSpan.FromMilliseconds(2500));
                agentReachable = ping.Success;
            }
            catch
            {
                agentReachable = false;
            }

            if (!agentReachable)
            {
                bool forceExit = ConfirmDialog.ShowConfirm(
                    "Agent is not responding",
                    "ChargePilot could not reach the background Agent to verify Conservation mode. Exit the tray client anyway?",
                    confirmLabel: "Exit ChargePilot anyway",
                    cancelLabel: "Keep open",
                    tone: SemanticTone.Warning,
                    isDestructive: true);
                if (forceExit)
                {
                    isExiting = true;
                    Shutdown();
                    return;
                }

                refreshTimer?.Start();
                return;
            }

            // 2. Agent is reachable: request verified Conservation restore & clean shutdown.
            long restoreMs = Math.Clamp(viewModel?.Settings.ShutdownRestoreTimeoutMilliseconds ?? 5000, 1000, 15000);
            AgentResponse response = await exitClient.ExitApplicationAsync(
                TimeSpan.FromMilliseconds(restoreMs + 5000));
            if (!response.Success)
            {
                ConfirmDialog.ShowNotice(
                    "ChargePilot could not confirm a safe exit",
                    response.Error ?? "Conservation mode could not be directly verified before exit. ChargePilot remains open.",
                    SemanticTone.Danger);
                refreshTimer?.Start();
                return;
            }

            isExiting = true;
            Shutdown();
        }
        catch (Exception exception)
        {
            bool forceExit = ConfirmDialog.ShowConfirm(
                "Safe exit timed out",
                $"ChargePilot could not confirm a safe exit ({exception.Message}). Exit the tray client anyway?",
                confirmLabel: "Exit ChargePilot anyway",
                cancelLabel: "Keep open",
                tone: SemanticTone.Warning,
                isDestructive: true);
            if (forceExit)
            {
                isExiting = true;
                Shutdown();
                return;
            }

            refreshTimer?.Start();
        }
        finally
        {
            exitInProgress = false;
        }
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!isExiting)
        {
            e.Cancel = true;
            mainWindow?.Hide();
        }
    }

    private void MainWindow_Closed(object? sender, EventArgs e) => mainWindow = null;

    private void WidgetWindow_Closed(object? sender, EventArgs e)
    {
        if (widgetWindow is not null)
        {
            widgetWindow.Closed -= WidgetWindow_Closed;
            widgetWindow = null;
        }

        viewModel?.SetWidgetVisible(false);
    }

    private void SettingsWindow_Closed(object? sender, EventArgs e)
    {
        if (settingsWindow is not null)
        {
            settingsWindow.Closed -= SettingsWindow_Closed;
            settingsWindow = null;
        }
    }

    private void DiagnosticsWindow_Closed(object? sender, EventArgs e)
    {
        if (diagnosticsWindow is not null)
        {
            diagnosticsWindow.Closed -= DiagnosticsWindow_Closed;
            diagnosticsWindow = null;
        }
    }

    private void OnboardingWindow_Closed(object? sender, EventArgs e)
    {
        if (onboardingWindow is not null)
        {
            onboardingWindow.Closed -= OnboardingWindow_Closed;
            onboardingWindow = null;
        }
    }

    private void CaptureAndExit(Window window, string path)
    {
        try
        {
            ScreenshotExporter.Capture(window, path, previewScale);
        }
        finally
        {
            isExiting = true;
            Shutdown();
        }
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Prevent transient UI exceptions from silently terminating the tray host
        // unless the process is already exiting.
        if (!isExiting)
        {
            e.Handled = true;
        }
    }

    private static void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        isExiting = true;
        DispatcherUnhandledException -= App_DispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException -= TaskScheduler_UnobservedTaskException;

        ThemeManager.ThemeChanged -= ThemeManager_ThemeChanged;
        ThemeManager.StopSystemTracking();

        if (refreshTimer is not null)
        {
            refreshTimer.Stop();
            refreshTimer.Tick -= RefreshTimer_Tick;
            refreshTimer = null;
        }

        if (viewModel is not null)
        {
            viewModel.StatusChanged -= ViewModel_StatusChanged;
            viewModel.ConnectionChanged -= ViewModel_ConnectionChanged;
        }

        toastManager?.Dispose();
        toastManager = null;

        trayController?.Dispose();
        trayController = null;

        CloseWindowCleanly(ref settingsWindow, SettingsWindow_Closed);
        CloseWindowCleanly(ref diagnosticsWindow, DiagnosticsWindow_Closed);
        CloseWindowCleanly(ref onboardingWindow, OnboardingWindow_Closed);
        CloseWindowCleanly(ref widgetWindow, WidgetWindow_Closed);

        if (mainWindow is not null)
        {
            mainWindow.PopupSizeChanged -= MainWindow_PopupSizeChanged;
            mainWindow.Closing -= MainWindow_Closing;
            mainWindow.Closed -= MainWindow_Closed;
            mainWindow.Close();
            mainWindow = null;
        }

        preferencesStore.Flush(TimeSpan.FromSeconds(2));
        viewModel = null;
        singleInstanceBridge?.Dispose();
        singleInstanceBridge = null;
        base.OnExit(e);
    }

    private static void CloseWindowCleanly<TWindow>(ref TWindow? window, EventHandler closedHandler)
        where TWindow : Window
    {
        if (window is null)
        {
            return;
        }

        window.Closed -= closedHandler;
        window.Close();
        window = null;
    }

    private static string? ReadArgument(IReadOnlyList<string> args, string name)
    {
        string prefix = name + "=";
        string? value = args.FirstOrDefault(argument => argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (value is not null)
        {
            return value[prefix.Length..];
        }

        for (int index = 0; index < args.Count - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[index + 1];
            }
        }

        return null;
    }

    private static bool HasArgument(IReadOnlyList<string> args, string name) =>
        args.Any(argument => string.Equals(argument, name, StringComparison.OrdinalIgnoreCase));

    private string ConnectionContext(string state)
    {
        if (viewModel?.Status is not AgentStatusSnapshot status)
        {
            return state;
        }

        string battery = status.BatteryPercentage is int percentage ? $"{percentage}%" : "Battery unavailable";
        string mode = status.LastVerifiedMode?.DisplayName() ?? "Mode unverified";
        return $"{battery}{StatusFormatter.Separator}{mode}{StatusFormatter.Separator}{state}";
    }

    private static NotificationContent CreatePreviewNotification(string scenario) => scenario.Trim().ToLowerInvariant() switch
    {
        "rapid" => new(NotificationKind.RapidBoostStarted, "Rapid boost started", "72% \u00B7 Target 80% \u00B7 Mode Rapid", NotificationSeverity.Informational, "Open"),
        "securing" => new(NotificationKind.TargetSecuring, "Securing target", "79% \u00B7 Conservation verified \u00B7 Still charging", NotificationSeverity.Warning),
        "fault" => new(NotificationKind.ModeVerificationFailed, "Mode verification failed", "81% \u00B7 Lenovo mode not verified", NotificationSeverity.Error, "Open diagnostics"),
        "off" or "guardian-off" => new(NotificationKind.AutomaticControlPaused, "Guardian paused", "80% \u00B7 Mode Normal \u00B7 Target not enforced", NotificationSeverity.Warning, "Resume"),
        _ => new(NotificationKind.ProtectedAtTarget, "Protected at target", "80% \u00B7 Conservation verified \u00B7 Not charging", NotificationSeverity.Informational),
    };
}
