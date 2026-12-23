using System.Windows;
using WpfRect = System.Windows.Rect;

namespace ChargePilot.App;

/// <summary>
/// Manages vertically stacked, non-activating notification toasts at the bottom-right
/// of the primary work area. Never calls Activate() so foreground apps and games keep focus.
/// </summary>
public sealed class ToastManager : IDisposable
{
    private const int MaximumConcurrentToasts = 3;
    private const double EdgeMargin = 16;
    private const double StackGap = 10;

    private readonly List<ToastWindow> activeToasts = new();
    private readonly Func<bool> reduceMotionProvider;
    private readonly Action<NotificationContent> onActionRequested;
    private bool disposed;

    public ToastManager(
        Func<bool> reduceMotionProvider,
        Action<NotificationContent> onActionRequested)
    {
        this.reduceMotionProvider = reduceMotionProvider;
        this.onActionRequested = onActionRequested;
    }

    public void Show(NotificationContent content)
    {
        if (disposed)
        {
            return;
        }

        while (activeToasts.Count >= MaximumConcurrentToasts)
        {
            ToastWindow oldest = activeToasts[0];
            activeToasts.RemoveAt(0);
            oldest.Close();
        }

        var toast = new ToastWindow(content, reduceMotionProvider());
        toast.ActionRequested += Toast_ActionRequested;
        toast.SizeChanged += Toast_SizeChanged;
        toast.Closed += Toast_Closed;
        activeToasts.Add(toast);

        toast.Show();
        RepositionStack();
    }

    public void RepositionStack()
    {
        WpfRect workArea = SystemParameters.WorkArea;
        double currentBottom = workArea.Bottom - EdgeMargin;

        for (int index = activeToasts.Count - 1; index >= 0; index--)
        {
            ToastWindow toast = activeToasts[index];
            double width = toast.ActualWidth > 0 ? toast.ActualWidth : toast.Width;
            double height = toast.ActualHeight > 0 ? toast.ActualHeight : Math.Max(82, toast.MinHeight);
            toast.Left = Math.Max(workArea.Left + EdgeMargin, workArea.Right - width - EdgeMargin);
            toast.Top = Math.Max(workArea.Top + EdgeMargin, currentBottom - height);
            currentBottom = toast.Top - StackGap;
        }
    }

    private void Toast_ActionRequested(object? sender, EventArgs e)
    {
        if (sender is ToastWindow toast)
        {
            onActionRequested(toast.Notification);
        }
    }

    private void Toast_SizeChanged(object sender, SizeChangedEventArgs e) => RepositionStack();

    private void Toast_Closed(object? sender, EventArgs e)
    {
        if (sender is ToastWindow toast)
        {
            toast.ActionRequested -= Toast_ActionRequested;
            toast.SizeChanged -= Toast_SizeChanged;
            toast.Closed -= Toast_Closed;
            activeToasts.Remove(toast);
            RepositionStack();
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        foreach (ToastWindow toast in activeToasts.ToArray())
        {
            toast.Close();
        }

        activeToasts.Clear();
    }
}
