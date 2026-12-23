using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace ChargePilot.App;

public partial class DiagnosticsWindow : Window
{
    private readonly DiagnosticsViewModel viewModel;

    public DiagnosticsWindow(MainViewModel mainViewModel)
    {
        viewModel = new DiagnosticsViewModel(mainViewModel);
        InitializeComponent();
        DataContext = viewModel;
        DwmWindowChromeHelper.Attach(this, smallCorners: false, fixMaximizeBounds: true);
    }

    public bool TechnicalDetailsExpanded
    {
        get => viewModel.TechnicalDetailsExpanded;
        set => viewModel.TechnicalDetailsExpanded = value;
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        _ = viewModel.Main.RefreshAsync();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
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
        else if (e.Key == Key.F5)
        {
            Refresh_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await viewModel.Main.RefreshAsync();
        }
        catch
        {
            // Refresh errors surface via ViewModel connection state.
        }
    }

    private async void RefreshStartup_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await viewModel.Main.RefreshStartupHealthAsync();
        }
        catch
        {
            // Handled via ViewModel state.
        }
    }

    private async void ClearFault_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await viewModel.Main.ClearFaultAsync();
        }
        catch
        {
            // Handled via ViewModel state.
        }
    }

    private async void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(viewModel.Main.StatusJson);
            await viewModel.NotifyCopiedAsync();
        }
        catch
        {
            // Clipboard contention must not interrupt diagnostics.
        }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export ChargePilot diagnostic snapshot",
                Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
                FileName = $"chargepilot-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.json",
            };
            if (dialog.ShowDialog(this) == true)
            {
                File.WriteAllText(dialog.FileName, viewModel.Main.StatusJson);
            }
        }
        catch
        {
            // File save errors do not affect live diagnostics display.
        }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        string path = viewModel.UserDataFolderPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{path}\"",
                UseShellExecute = true,
            });
        }
        catch
        {
            // Explorer launch is best-effort.
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        viewModel.Detach();
        base.OnClosed(e);
    }
}
