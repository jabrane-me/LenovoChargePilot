using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;

namespace ChargePilot.App;

public partial class WidgetWindow : Window
{
    private readonly WidgetViewModel viewModel;
    private readonly DispatcherTimer positionSaveTimer;
    private double pendingLeft;
    private double pendingTop;
    private bool hasPendingPosition;

    public WidgetWindow(MainViewModel mainViewModel)
    {
        viewModel = new WidgetViewModel(mainViewModel);
        InitializeComponent();
        DataContext = viewModel;
        DwmWindowChromeHelper.Attach(this);

        Topmost = viewModel.WidgetPinned;
        PinToggle.IsChecked = viewModel.WidgetPinned;
        PinMenuItem.IsChecked = viewModel.WidgetPinned;

        positionSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        positionSaveTimer.Tick += PositionSaveTimer_Tick;

        RestoreClampedPosition(mainViewModel.WidgetLeft, mainViewModel.WidgetTop);
        LocationChanged += WidgetWindow_LocationChanged;
        SystemEvents.DisplaySettingsChanged += SystemEvents_DisplaySettingsChanged;
    }

    private void RestoreClampedPosition(double? savedLeft, double? savedTop)
    {
        IReadOnlyList<WpfRect> workAreas = WindowPlacementService.GetAllWorkAreasDip();
        if (savedLeft is double left && savedTop is double top && !double.IsNaN(left) && !double.IsNaN(top))
        {
            WpfPoint clamped = WindowPlacementService.ClampBoundsToWorkArea(left, top, Width, Height, workAreas);
            Left = clamped.X;
            Top = clamped.Y;
        }
        else
        {
            WpfRect primary = SystemParameters.WorkArea;
            Left = Math.Max(primary.Left + 16, primary.Right - Width - 20);
            Top = Math.Max(primary.Top + 16, primary.Bottom - Height - 20);
        }
    }

    private void Surface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            App.Current.ShowMainWindow();
            e.Handled = true;
            return;
        }

        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
                FlushPendingPosition();
            }
            catch (InvalidOperationException)
            {
                // Mouse button released before DragMove started.
            }
        }
    }

    private void Surface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        FlushPendingPosition();
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        bool pinned = PinToggle.IsChecked == true;
        ApplyPinned(pinned);
    }

    private void PinMenu_Click(object sender, RoutedEventArgs e)
    {
        ApplyPinned(PinMenuItem.IsChecked);
    }

    private void ApplyPinned(bool pinned)
    {
        Topmost = pinned;
        PinToggle.IsChecked = pinned;
        PinMenuItem.IsChecked = pinned;
        viewModel.SetPinned(pinned);
    }

    private void OpenPopup_Click(object sender, RoutedEventArgs e) => App.Current.ShowMainWindow();

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        FlushPendingPosition();
        Hide();
        viewModel.HideWidget();
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            viewModel.HideWidget();
            e.Handled = true;
        }
    }

    private void WidgetWindow_LocationChanged(object? sender, EventArgs e)
    {
        if (!IsVisible || double.IsNaN(Left) || double.IsNaN(Top))
        {
            return;
        }

        // Debounce position persistence so dragging never hammers ui-preferences.json per pixel.
        pendingLeft = Left;
        pendingTop = Top;
        hasPendingPosition = true;
        positionSaveTimer.Stop();
        positionSaveTimer.Start();
    }

    private void PositionSaveTimer_Tick(object? sender, EventArgs e)
    {
        FlushPendingPosition();
    }

    private void FlushPendingPosition()
    {
        positionSaveTimer.Stop();
        if (!hasPendingPosition)
        {
            return;
        }

        hasPendingPosition = false;
        viewModel.SetPosition(pendingLeft, pendingTop);
    }

    private void SystemEvents_DisplaySettingsChanged(object? sender, EventArgs e)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            IReadOnlyList<WpfRect> workAreas = WindowPlacementService.GetAllWorkAreasDip();
            WpfPoint clamped = WindowPlacementService.ClampBoundsToWorkArea(Left, Top, Width, Height, workAreas);
            Left = clamped.X;
            Top = clamped.Y;
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        FlushPendingPosition();
        positionSaveTimer.Tick -= PositionSaveTimer_Tick;
        LocationChanged -= WidgetWindow_LocationChanged;
        SystemEvents.DisplaySettingsChanged -= SystemEvents_DisplaySettingsChanged;
        viewModel.Detach();
        base.OnClosed(e);
    }
}
