using System.Windows;
using System.Windows.Input;

namespace ChargePilot.App;

public partial class OnboardingWindow : Window
{
    private readonly MainViewModel viewModel;

    public OnboardingWindow(MainViewModel viewModel)
    {
        this.viewModel = viewModel;
        InitializeComponent();
        DwmWindowChromeHelper.Attach(this);
    }

    /// <summary>
    /// Exposed for unit verification of checkbox persistence semantics.
    /// </summary>
    public bool DontShowAgainChecked
    {
        get => DontShowAgainCheckBox.IsChecked == true;
        set => DontShowAgainCheckBox.IsChecked = value;
    }

    public void CompleteAndClose()
    {
        // Checking "Don't show again" persists OnboardingCompleted = true.
        if (DontShowAgainCheckBox.IsChecked == true)
        {
            viewModel.CompleteOnboarding();
        }

        Close();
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

    private void Close_Click(object sender, RoutedEventArgs e) => CompleteAndClose();

    private void Done_Click(object sender, RoutedEventArgs e) => CompleteAndClose();

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CompleteAndClose();
            e.Handled = true;
        }
    }
}
