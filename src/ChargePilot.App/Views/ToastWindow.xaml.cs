using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace ChargePilot.App;

public partial class ToastWindow : Window
{
    private readonly DispatcherTimer dismissTimer = new();
    private readonly bool reduceMotion;
    private bool closed;

    public ToastWindow(NotificationContent content, bool reduceMotion = false)
    {
        Notification = content;
        this.reduceMotion = reduceMotion;
        InitializeComponent();
        DataContext = this;
        DwmWindowChromeHelper.Attach(this, smallCorners: false, fixMaximizeBounds: false, noActivate: true);

        dismissTimer.Interval = TimeSpan.FromSeconds(5);
        dismissTimer.Tick += DismissTimer_Tick;
        Loaded += ToastWindow_Loaded;

        if (!reduceMotion)
        {
            Opacity = 0;
        }
    }

    public NotificationContent Notification { get; }

    public Visibility ActionVisibility =>
        string.IsNullOrWhiteSpace(Notification.ActionLabel) ? Visibility.Collapsed : Visibility.Visible;

    public event EventHandler? ActionRequested;

    public SemanticTone ToastTone => Notification.Severity switch
    {
        NotificationSeverity.Error => SemanticTone.Danger,
        NotificationSeverity.Warning => SemanticTone.Warning,
        _ when Notification.Kind == NotificationKind.ProtectedAtTarget => SemanticTone.Success,
        _ when Notification.Kind == NotificationKind.RapidBoostStarted => SemanticTone.Rapid,
        _ => SemanticTone.Accent,
    };

    public Geometry IconGeometry => Notification.Kind switch
    {
        NotificationKind.ProtectedAtTarget or NotificationKind.TargetSecuring => (Geometry)FindResource("StateMarkGeometry"),
        NotificationKind.StandardBoostStarted or NotificationKind.RechargeSessionResumed => (Geometry)FindResource("BoostUpGeometry"),
        NotificationKind.RapidBoostStarted => (Geometry)FindResource("BoltGeometry"),
        NotificationKind.GuardianEnabled => (Geometry)FindResource("ShieldGeometry"),
        NotificationKind.AutomaticControlPaused => (Geometry)FindResource("PauseGeometry"),
        NotificationKind.ChargePlanChanged => (Geometry)FindResource("RailGeometry"),
        NotificationKind.StartupNeedsAttention or NotificationKind.StartupTaskUnhealthy => (Geometry)FindResource("WarningGeometry"),
        NotificationKind.ModeVerificationFailed
            or NotificationKind.ProtectionRestorationFailed
            or NotificationKind.BackendUnavailable
            or NotificationKind.GuardianCannotEnforceTarget
            or NotificationKind.AgentUnavailable => (Geometry)FindResource("FailureGeometry"),
        NotificationKind.BatteryTelemetryUnavailable => (Geometry)FindResource("WarningGeometry"),
        NotificationKind.ChargerDisconnected or NotificationKind.ChargerReconnected => (Geometry)FindResource("PlugGeometry"),
        _ => (Geometry)FindResource("HealthyCheckGeometry"),
    };

    private void ToastWindow_Loaded(object? sender, RoutedEventArgs e)
    {
        Loaded -= ToastWindow_Loaded;
        if (!reduceMotion)
        {
            BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(160)))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                });
        }

        dismissTimer.Start();
    }

    private void DismissTimer_Tick(object? sender, EventArgs e)
    {
        dismissTimer.Stop();
        if (!closed)
        {
            Close();
        }
    }

    private void Window_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        dismissTimer.Stop();
    }

    private void Window_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!closed)
        {
            dismissTimer.Start();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Action_Click(object sender, RoutedEventArgs e)
    {
        ActionRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        dismissTimer.Stop();
        dismissTimer.Tick -= DismissTimer_Tick;
        base.OnClosed(e);
    }
}
