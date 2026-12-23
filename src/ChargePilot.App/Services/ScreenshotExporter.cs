using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ChargePilot.App;

/// <summary>
/// Captures crisp vector-rendered WPF snapshots at 1.0x-2.0x DPI without applying
/// duplicate Window.LayoutTransform scaling.
/// </summary>
public static class ScreenshotExporter
{
    public static void Capture(FrameworkElement element, string path, double rasterScale = 1)
    {
        ArgumentNullException.ThrowIfNull(element);
        rasterScale = Math.Clamp(rasterScale, 1d, 2d);

        element.UpdateLayout();
        double logicalWidth = Math.Max(1d, element.ActualWidth);
        double logicalHeight = Math.Max(1d, element.ActualHeight);

        int pixelWidth = Math.Max(1, (int)Math.Ceiling(logicalWidth * rasterScale));
        int pixelHeight = Math.Max(1, (int)Math.Ceiling(logicalHeight * rasterScale));
        double dpi = 96d * rasterScale;

        var visual = new DrawingVisual();
        using (DrawingContext context = visual.RenderOpen())
        {
            var brush = new VisualBrush(element)
            {
                Stretch = Stretch.None,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top,
            };
            context.DrawRectangle(brush, null, new Rect(0, 0, logicalWidth, logicalHeight));
        }

        var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(visual);

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream stream = File.Create(path);
        encoder.Save(stream);
    }
}
