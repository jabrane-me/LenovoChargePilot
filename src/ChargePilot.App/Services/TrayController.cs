using ChargePilot.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace ChargePilot.App;

/// <summary>
/// Owns the Windows notification-area NotifyIcon and ContextMenuStrip.
/// Caches DPI-matched icons per state/polarity, updates menu items in-place
/// (zero Clear() leaks), and uses clean single left-click toggle (no DoubleClick flicker).
/// </summary>
public sealed class TrayController : IDisposable
{
    private readonly Dictionary<(TrayVisualState State, int SizePx, bool LightTaskbar), Drawing.Icon> iconCache = new();
    private readonly Forms.NotifyIcon notifyIcon;
    private readonly Forms.ContextMenuStrip menu;
    private readonly Forms.ToolStripMenuItem openItem;
    private readonly Forms.ToolStripMenuItem sleepSafelyItem;
    private readonly Forms.ToolStripMenuItem guardianToggleItem;
    private readonly Forms.ToolStripMenuItem clearFaultItem;
    private readonly Forms.ToolStripMenuItem settingsItem;
    private readonly Forms.ToolStripMenuItem diagnosticsItem;
    private readonly Forms.ToolStripMenuItem widgetToggleItem;
    private readonly Forms.ToolStripMenuItem onboardingItem;
    private readonly Forms.ToolStripMenuItem exitItem;

    private readonly Func<bool> isPopupVisible;
    private readonly Action<Drawing.Point> onPrimaryToggle;
    private readonly Action onHidePopup;
    private bool gestureStartedWithPopupVisible;
    private (TrayVisualState State, int SizePx, bool LightTaskbar)? activeIconKey;
    private bool disposed;

    public TrayController(
        Func<bool> isPopupVisible,
        Action<Drawing.Point> onPrimaryToggle,
        Action onHidePopup,
        Action onOpenPopup,
        Func<Task> onSleepSafely,
        Func<Task> onToggleGuardian,
        Func<Task> onClearFault,
        Action onOpenSettings,
        Action onOpenDiagnostics,
        Action onToggleWidget,
        Action onOpenOnboarding,
        Action onExit)
    {
        this.isPopupVisible = isPopupVisible;
        this.onPrimaryToggle = onPrimaryToggle;
        this.onHidePopup = onHidePopup;

        menu = new Forms.ContextMenuStrip();
        openItem = CreateItem("Open ChargePilot", onOpenPopup);
        sleepSafelyItem = CreateAsyncItem("Sleep safely", onSleepSafely);
        guardianToggleItem = CreateAsyncItem("Enable Guardian", onToggleGuardian);
        clearFaultItem = CreateAsyncItem("Retry recovery", onClearFault);
        clearFaultItem.Visible = false;
        settingsItem = CreateItem("Settings", onOpenSettings);
        diagnosticsItem = CreateItem("Diagnostics", onOpenDiagnostics);
        widgetToggleItem = CreateItem("Show compact widget", onToggleWidget);
        onboardingItem = CreateItem("How ChargePilot works", onOpenOnboarding);
        exitItem = CreateItem("Exit ChargePilot", onExit);

        menu.Items.AddRange(new Forms.ToolStripItem[]
        {
            openItem,
            sleepSafelyItem,
            guardianToggleItem,
            clearFaultItem,
            new Forms.ToolStripSeparator(),
            settingsItem,
            diagnosticsItem,
            widgetToggleItem,
            onboardingItem,
            new Forms.ToolStripSeparator(),
            exitItem,
        });

        notifyIcon = new Forms.NotifyIcon
        {
            ContextMenuStrip = menu,
            Text = TrayIconFactory.BuildTooltip(null, connected: false),
            Visible = true,
        };
        notifyIcon.MouseDown += NotifyIcon_MouseDown;
        notifyIcon.MouseUp += NotifyIcon_MouseUp;

        ApplyIcon(TrayVisualState.Attention);
    }

    public Drawing.Point? LastAnchorScreenPoint { get; private set; }

    public void Update(MainViewModel viewModel)
    {
        if (disposed)
        {
            return;
        }

        AgentStatusSnapshot? status = viewModel.Status;
        bool connected = viewModel.IsConnected;

        notifyIcon.Text = TrayIconFactory.BuildTooltip(status, connected && status is not null);
        ApplyIcon(TrayIconFactory.FromStatus(status, connected));

        sleepSafelyItem.Enabled = viewModel.CanSleepSafely && !viewModel.IsBusy;
        sleepSafelyItem.ToolTipText = viewModel.SafeSleepToolTip;

        guardianToggleItem.Text = viewModel.IsGuardianOn ? "Pause automatic control" : "Enable Guardian";
        guardianToggleItem.Enabled = connected && !viewModel.IsBusy;

        clearFaultItem.Visible = viewModel.CanClearFault;
        clearFaultItem.Enabled = viewModel.CanClearFault && !viewModel.IsBusy;

        widgetToggleItem.Text = viewModel.WidgetVisible ? "Hide compact widget" : "Show compact widget";
    }

    public void RefreshVisualPolarity(MainViewModel? viewModel)
    {
        if (disposed)
        {
            return;
        }

        TrayVisualState state = viewModel is null
            ? TrayVisualState.Attention
            : TrayIconFactory.FromStatus(viewModel.Status, viewModel.IsConnected);
        ApplyIcon(state);
    }

    private void ApplyIcon(TrayVisualState state)
    {
        int sizePx = TrayIconFactory.GetSystemSmallIconSize();
        bool isLightTaskbar = ThemeManager.IsSystemTaskbarLight();
        var key = (state, sizePx, isLightTaskbar);
        if (activeIconKey == key)
        {
            return;
        }

        if (!iconCache.TryGetValue(key, out Drawing.Icon? icon))
        {
            icon = TrayIconFactory.Create(state, sizePx, isLightTaskbar);
            iconCache[key] = icon;
        }

        notifyIcon.Icon = icon;
        activeIconKey = key;
    }

    private void NotifyIcon_MouseDown(object? sender, Forms.MouseEventArgs e)
    {
        if (e.Button == Forms.MouseButtons.Left)
        {
            gestureStartedWithPopupVisible = isPopupVisible();
        }
    }

    private void NotifyIcon_MouseUp(object? sender, Forms.MouseEventArgs e)
    {
        LastAnchorScreenPoint = Forms.Cursor.Position;
        if (e.Button != Forms.MouseButtons.Left)
        {
            return;
        }

        bool dismiss = gestureStartedWithPopupVisible;
        gestureStartedWithPopupVisible = false;
        if (dismiss)
        {
            onHidePopup();
        }
        else
        {
            onPrimaryToggle(LastAnchorScreenPoint.Value);
        }
    }

    private static Forms.ToolStripMenuItem CreateItem(string text, Action callback)
    {
        var item = new Forms.ToolStripMenuItem(text);
        item.Click += (_, _) => callback();
        return item;
    }

    private static Forms.ToolStripMenuItem CreateAsyncItem(string text, Func<Task> callback)
    {
        var item = new Forms.ToolStripMenuItem(text);
        item.Click += async (_, _) =>
        {
            try
            {
                await callback();
            }
            catch
            {
                // Surface errors via ViewModel state; never crash WinForms click callback.
            }
        };
        return item;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        notifyIcon.MouseDown -= NotifyIcon_MouseDown;
        notifyIcon.MouseUp -= NotifyIcon_MouseUp;
        notifyIcon.Visible = false;
        notifyIcon.Icon = null;
        notifyIcon.Dispose();
        menu.Dispose();

        foreach (Drawing.Icon icon in iconCache.Values)
        {
            icon.Dispose();
        }

        iconCache.Clear();
    }
}
