using System.Windows;
using System.Windows.Input;

namespace ChargePilot.App;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog(
        string title,
        string message,
        string confirmLabel = "Confirm",
        string? cancelLabel = "Cancel",
        SemanticTone tone = SemanticTone.Accent,
        bool isDestructive = false)
    {
        DialogTitle = title;
        Message = message;
        ConfirmLabel = confirmLabel;
        CancelLabel = cancelLabel ?? string.Empty;
        ShowCancel = !string.IsNullOrWhiteSpace(cancelLabel);
        Tone = tone;
        IsDestructive = isDestructive;

        InitializeComponent();
        DataContext = this;
        DwmWindowChromeHelper.Attach(this);
    }

    public string DialogTitle { get; }
    public string Message { get; }
    public string ConfirmLabel { get; }
    public string CancelLabel { get; }
    public bool ShowCancel { get; }
    public SemanticTone Tone { get; }
    public bool IsDestructive { get; }

    public static bool ShowConfirm(
        string title,
        string message,
        string confirmLabel = "Confirm",
        string cancelLabel = "Cancel",
        SemanticTone tone = SemanticTone.Accent,
        bool isDestructive = false,
        Window? owner = null)
    {
        var dialog = new ConfirmDialog(title, message, confirmLabel, cancelLabel, tone, isDestructive);
        if (owner is not null && owner.IsVisible)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        return dialog.ShowDialog() == true;
    }

    public static void ShowNotice(
        string title,
        string message,
        SemanticTone tone = SemanticTone.Warning,
        Window? owner = null)
    {
        var dialog = new ConfirmDialog(title, message, confirmLabel: "OK", cancelLabel: null, tone: tone, isDestructive: false);
        if (owner is not null && owner.IsVisible)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        _ = dialog.ShowDialog();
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
                // Ignore if mouse button was released before DragMove began.
            }
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
            e.Handled = true;
        }
    }
}
