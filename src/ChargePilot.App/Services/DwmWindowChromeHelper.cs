using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace ChargePilot.App;

/// <summary>
/// Integrates native Windows 11 DWM rounded corners, immersive dark titlebar/border
/// attributes, non-activating notification window styles, and taskbar-safe maximize
/// handling for WindowChrome surfaces.
/// </summary>
public static class DwmWindowChromeHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpRound = 2;
    private const int DwmwcpRoundSmall = 3;

    private const int GwlExStyle = -20;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;

    public static void Attach(Window window, bool smallCorners = false, bool fixMaximizeBounds = false, bool noActivate = false)
    {
        ArgumentNullException.ThrowIfNull(window);

        void ApplyWhenReady()
        {
            IntPtr handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            if (noActivate)
            {
                ApplyNoActivateStyle(handle);
            }

            ApplyDwmAttributes(handle, ThemeManager.IsDark, smallCorners);

            if (fixMaximizeBounds && HwndSource.FromHwnd(handle) is HwndSource source)
            {
                source.AddHook(MaximizeBoundsHook);
                window.Closed += (_, _) => source.RemoveHook(MaximizeBoundsHook);
            }
        }

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
        {
            ApplyWhenReady();
        }
        else
        {
            void OnSourceInitialized(object? sender, EventArgs args)
            {
                window.SourceInitialized -= OnSourceInitialized;
                ApplyWhenReady();
            }

            window.SourceInitialized += OnSourceInitialized;
        }
    }

    public static void SyncTheme(Window window, bool isDark)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        ApplyDwmAttributes(handle, isDark, smallCorners: false, updateCorners: false);
    }

    private static void ApplyDwmAttributes(IntPtr handle, bool isDark, bool smallCorners, bool updateCorners = true)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            return;
        }

        try
        {
            int darkValue = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref darkValue, sizeof(int));

            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                if (updateCorners)
                {
                    int cornerPreference = smallCorners ? DwmwcpRoundSmall : DwmwcpRound;
                    _ = DwmSetWindowAttribute(handle, DwmwaWindowCornerPreference, ref cornerPreference, sizeof(int));
                }

                // Subtle 1px Win11 DWM border aligned with our theme palette (COLORREF is 0x00BBGGRR).
                uint borderColorRef = isDark ? 0x0044382Eu : 0x00E2D7CEu;
                if (System.Windows.Application.Current?.TryFindResource("BorderBrush") is SolidColorBrush brush)
                {
                    System.Windows.Media.Color color = brush.Color;
                    borderColorRef = (uint)(color.R | (color.G << 8) | (color.B << 16));
                }

                _ = DwmSetWindowAttribute(handle, DwmwaBorderColor, ref borderColorRef, sizeof(uint));
            }
        }
        catch
        {
            // DWM visual refinements are strictly progressive enhancements.
        }
    }

    private static void ApplyNoActivateStyle(IntPtr handle)
    {
        try
        {
            IntPtr style = GetWindowLongPtr(handle, GwlExStyle);
            IntPtr updated = new(style.ToInt64() | WsExNoActivate | WsExToolWindow);
            _ = SetWindowLongPtr(handle, GwlExStyle, updated);
        }
        catch
        {
            // Keep notification rendering even if extended style cannot be modified.
        }
    }

    private static IntPtr MaximizeBoundsHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmGetMinMaxInfo && lParam != IntPtr.Zero)
        {
            IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor != IntPtr.Zero)
            {
                MonitorInfo monitorInfo = new() { Size = Marshal.SizeOf<MonitorInfo>() };
                if (GetMonitorInfo(monitor, ref monitorInfo))
                {
                    MinMaxInfo minMax = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                    RectStruct work = monitorInfo.WorkArea;
                    RectStruct bounds = monitorInfo.MonitorArea;
                    minMax.MaxPosition.X = Math.Abs(work.Left - bounds.Left);
                    minMax.MaxPosition.Y = Math.Abs(work.Top - bounds.Top);
                    minMax.MaxSize.X = Math.Abs(work.Right - work.Left);
                    minMax.MaxSize.Y = Math.Abs(work.Bottom - work.Top);
                    Marshal.StructureToPtr(minMax, lParam, fDeleteOld: true);
                }
            }
        }

        return IntPtr.Zero;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref uint pvAttribute, int cbAttribute);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectStruct
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public PointStruct Reserved;
        public PointStruct MaxSize;
        public PointStruct MaxPosition;
        public PointStruct MinTrackSize;
        public PointStruct MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public RectStruct MonitorArea;
        public RectStruct WorkArea;
        public uint Flags;
    }
}
