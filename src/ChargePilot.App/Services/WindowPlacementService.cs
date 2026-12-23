using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;

namespace ChargePilot.App;

public readonly record struct MonitorWorkArea(
    WpfRect WorkAreaPhysicalPx,
    WpfRect MonitorBoundsPhysicalPx,
    double DpiScaleX,
    double DpiScaleY)
{
    public double WorkAreaHeightDip => WorkAreaPhysicalPx.Height / Math.Max(1d, DpiScaleY);
    public double WorkAreaWidthDip => WorkAreaPhysicalPx.Width / Math.Max(1d, DpiScaleX);
}

public static class WindowPlacementService
{
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const int MdtEffectiveDpi = 0;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    public static MonitorWorkArea GetMonitorForPhysicalPoint(int physicalX, int physicalY)
    {
        IntPtr monitor = MonitorFromPoint(new NativePoint { X = physicalX, Y = physicalY }, MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero)
        {
            MonitorInfo info = new() { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                (double dpiX, double dpiY) = GetMonitorDpiScale(monitor);
                return new MonitorWorkArea(
                    ToRect(info.WorkArea),
                    ToRect(info.MonitorArea),
                    dpiX,
                    dpiY);
            }
        }

        Forms.Screen fallback = Forms.Screen.FromPoint(new System.Drawing.Point(physicalX, physicalY));
        return new MonitorWorkArea(
            new WpfRect(fallback.WorkingArea.Left, fallback.WorkingArea.Top, fallback.WorkingArea.Width, fallback.WorkingArea.Height),
            new WpfRect(fallback.Bounds.Left, fallback.Bounds.Top, fallback.Bounds.Width, fallback.Bounds.Height),
            1d,
            1d);
    }

    public static IReadOnlyList<WpfRect> GetAllWorkAreasDip()
    {
        var result = new List<WpfRect>();
        foreach (Forms.Screen screen in Forms.Screen.AllScreens)
        {
            MonitorWorkArea area = GetMonitorForPhysicalPoint(
                screen.WorkingArea.Left + (screen.WorkingArea.Width / 2),
                screen.WorkingArea.Top + (screen.WorkingArea.Height / 2));
            // Use WPF primary-relative DIP coordinates cleanly for single/same-DPI and fallback clamping.
            result.Add(new WpfRect(
                screen.WorkingArea.Left / area.DpiScaleX,
                screen.WorkingArea.Top / area.DpiScaleY,
                screen.WorkingArea.Width / area.DpiScaleX,
                screen.WorkingArea.Height / area.DpiScaleY));
        }

        if (result.Count == 0)
        {
            result.Add(SystemParameters.WorkArea);
        }

        return result;
    }

    /// <summary>
    /// Computes physical pixel window coordinates for a tray popup anchored to an exact
    /// physical screen point, accounting for taskbar edge (bottom/top/left/right) and
    /// target monitor DPI so mixed-DPI multi-monitor setups never drift onto the wrong screen.
    /// </summary>
    public static (int LeftPx, int TopPx) CalculatePopupPhysicalPosition(
        WpfPoint anchorPhysicalPx,
        MonitorWorkArea monitor,
        double popupWidthDip,
        double popupHeightDip,
        double edgeMarginDip = 10,
        double anchorGapDip = 10)
    {
        double scaleX = Math.Max(1d, monitor.DpiScaleX);
        double scaleY = Math.Max(1d, monitor.DpiScaleY);
        double widthPx = Math.Max(1d, popupWidthDip * scaleX);
        double heightPx = Math.Max(1d, popupHeightDip * scaleY);
        double marginX = edgeMarginDip * scaleX;
        double marginY = edgeMarginDip * scaleY;
        double gapY = anchorGapDip * scaleY;
        double gapX = anchorGapDip * scaleX;

        WpfRect work = monitor.WorkAreaPhysicalPx;
        WpfRect bounds = monitor.MonitorBoundsPhysicalPx;

        bool taskbarTop = work.Top > bounds.Top + 4;
        bool taskbarLeft = work.Left > bounds.Left + 4;
        bool taskbarRight = work.Right < bounds.Right - 4;

        double leftPx;
        double topPx;

        if (taskbarLeft)
        {
            leftPx = work.Left + gapX;
            topPx = anchorPhysicalPx.Y - (heightPx / 2d);
        }
        else if (taskbarRight)
        {
            leftPx = work.Right - widthPx - gapX;
            topPx = anchorPhysicalPx.Y - (heightPx / 2d);
        }
        else if (taskbarTop)
        {
            leftPx = anchorPhysicalPx.X - (widthPx / 2d);
            topPx = work.Top + gapY;
        }
        else
        {
            leftPx = anchorPhysicalPx.X - (widthPx / 2d);
            topPx = Math.Min(anchorPhysicalPx.Y, work.Bottom) - heightPx - gapY;
            if (topPx < work.Top + marginY)
            {
                topPx = anchorPhysicalPx.Y + gapY;
            }
        }

        double minLeft = work.Left + marginX;
        double maxLeft = Math.Max(minLeft, work.Right - widthPx - marginX);
        double minTop = work.Top + marginY;
        double maxTop = Math.Max(minTop, work.Bottom - heightPx - marginY);

        int clampedLeft = (int)Math.Round(Math.Clamp(leftPx, minLeft, maxLeft), MidpointRounding.AwayFromZero);
        int clampedTop = (int)Math.Round(Math.Clamp(topPx, minTop, maxTop), MidpointRounding.AwayFromZero);
        return (clampedLeft, clampedTop);
    }

    public static void PositionPopupForAnchor(Window window, System.Drawing.Point anchorPhysicalPx)
    {
        MonitorWorkArea monitor = GetMonitorForPhysicalPoint(anchorPhysicalPx.X, anchorPhysicalPx.Y);
        double popupWidthDip = !double.IsNaN(window.ActualWidth) && window.ActualWidth > 0 ? window.ActualWidth : window.Width;
        double popupHeightDip = !double.IsNaN(window.ActualHeight) && window.ActualHeight > 0 ? window.ActualHeight : window.Height;
        if (double.IsNaN(popupHeightDip) || popupHeightDip <= 0)
        {
            popupHeightDip = 620;
        }

        (int leftPx, int topPx) = CalculatePopupPhysicalPosition(
            new WpfPoint(anchorPhysicalPx.X, anchorPhysicalPx.Y),
            monitor,
            popupWidthDip,
            popupHeightDip);

        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero)
        {
            _ = SetWindowPos(handle, IntPtr.Zero, leftPx, topPx, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
        }
        else
        {
            // Before HWND creation, use target monitor scale as best initial approximation;
            // SourceInitialized/ShowFromTray immediately applies exact physical placement.
            window.Left = leftPx / Math.Max(1d, monitor.DpiScaleX);
            window.Top = topPx / Math.Max(1d, monitor.DpiScaleY);
        }
    }

    /// <summary>
    /// Ensures a restored floating window (such as the compact widget) stays visible
    /// inside an active monitor work area even after display disconnection or DPI changes.
    /// </summary>
    public static WpfPoint ClampBoundsToWorkArea(
        double left,
        double top,
        double width,
        double height,
        IReadOnlyList<WpfRect> workAreas,
        double margin = 12)
    {
        if (workAreas.Count == 0)
        {
            return new WpfPoint(left, top);
        }

        WpfRect candidate = new(left, top, Math.Max(1, width), Math.Max(1, height));
        WpfRect bestArea = workAreas[0];
        double bestOverlap = -1;
        double bestDistance = double.MaxValue;
        WpfPoint candidateCenter = new(candidate.Left + (candidate.Width / 2), candidate.Top + (candidate.Height / 2));

        foreach (WpfRect area in workAreas)
        {
            WpfRect intersection = WpfRect.Intersect(candidate, area);
            double overlap = intersection.IsEmpty ? 0 : intersection.Width * intersection.Height;
            if (overlap > bestOverlap)
            {
                bestOverlap = overlap;
                bestArea = area;
            }
            else if (bestOverlap <= 0)
            {
                WpfPoint center = new(area.Left + (area.Width / 2), area.Top + (area.Height / 2));
                double distance = Math.Pow(center.X - candidateCenter.X, 2) + Math.Pow(center.Y - candidateCenter.Y, 2);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    bestArea = area;
                }
            }
        }

        double minLeft = bestArea.Left + margin;
        double maxLeft = Math.Max(minLeft, bestArea.Right - width - margin);
        double minTop = bestArea.Top + margin;
        double maxTop = Math.Max(minTop, bestArea.Bottom - height - margin);
        return new WpfPoint(
            Math.Clamp(left, minLeft, maxLeft),
            Math.Clamp(top, minTop, maxTop));
    }

    private static (double DpiScaleX, double DpiScaleY) GetMonitorDpiScale(IntPtr monitor)
    {
        try
        {
            if (GetDpiForMonitor(monitor, MdtEffectiveDpi, out uint dpiX, out uint dpiY) == 0
                && dpiX >= 96
                && dpiY >= 96)
            {
                return (dpiX / 96d, dpiY / 96d);
            }
        }
        catch
        {
            // Fallback to 1.0 when Shcore is unavailable.
        }

        return (1d, 1d);
    }

    private static WpfRect ToRect(NativeRect rect) =>
        new(rect.Left, rect.Top, Math.Max(1, rect.Right - rect.Left), Math.Max(1, rect.Bottom - rect.Top));

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect MonitorArea;
        public NativeRect WorkArea;
        public uint Flags;
    }
}
