using System.Runtime.InteropServices;

namespace ChargePilot.Setup;

internal enum DialogResultChoice
{
    Ok,
    Yes,
    No,
    Cancel,
}

internal static class NativeDialogs
{
    private const uint MbOk = 0x00000000;
    private const uint MbYesNo = 0x00000004;
    private const uint MbIconError = 0x00000010;
    private const uint MbIconWarning = 0x00000030;
    private const uint MbIconInformation = 0x00000040;
    private const uint MbDefButton1 = 0x00000000;
    private const uint MbSetForeground = 0x00010000;
    private const int IdOk = 1;
    private const int IdCancel = 2;
    private const int IdYes = 6;
    private const int IdNo = 7;

    public static DialogResultChoice ConfirmYesNo(string title, string message)
    {
        int result = MessageBoxW(
            IntPtr.Zero,
            message,
            title,
            MbYesNo | MbIconInformation | MbDefButton1 | MbSetForeground);
        return MapResult(result);
    }

    public static void ShowInfo(string title, string message)
    {
        _ = MessageBoxW(IntPtr.Zero, message, title, MbOk | MbIconInformation | MbSetForeground);
    }

    public static void ShowWarning(string title, string message)
    {
        _ = MessageBoxW(IntPtr.Zero, message, title, MbOk | MbIconWarning | MbSetForeground);
    }

    public static void ShowError(string title, string message)
    {
        _ = MessageBoxW(IntPtr.Zero, message, title, MbOk | MbIconError | MbSetForeground);
    }

    private static DialogResultChoice MapResult(int result) => result switch
    {
        IdYes => DialogResultChoice.Yes,
        IdNo => DialogResultChoice.No,
        IdOk => DialogResultChoice.Ok,
        IdCancel => DialogResultChoice.Cancel,
        _ => DialogResultChoice.Cancel,
    };

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}

/// <summary>
/// Minimal, trim-safe native Win32 progress window with a DPI-scaled Segoe UI
/// status label and a Common Controls v6 marquee progress bar.
/// </summary>
internal sealed class NativeProgressWindow : IDisposable
{
    private const uint IccProgressClass = 0x00000020;
    private const uint WsOverlapped = 0x00000000;
    private const uint WsCaption = 0x00C00000;
    private const uint WsVisible = 0x10000000;
    private const uint WsChild = 0x40000000;
    private const uint WsExTopMost = 0x00000008;
    private const uint WsExClientEdge = 0x00000000;
    private const uint PbsMarquee = 0x08;
    private const uint PbmSetMarquee = 0x040A;
    private const uint WmSetFont = 0x0030;
    private const uint WmClose = 0x0010;
    private const uint WmDestroy = 0x0002;
    private const uint WmAppUpdateStatus = 0x8001;
    private const uint SpiGetWorkArea = 0x0030;
    private const int SwShow = 5;
    private const int ColorBtnFace = 15;
    private const uint SsLeftNoWordWrap = 0x0000000C;
    private const uint SsEndEllipsis = 0x00004000;
    private const int FwNormal = 400;
    private const int FwSemiBold = 600;
    private const uint DefaultCharset = 1;
    private const uint ClearTypeQuality = 5;

    private readonly string title;
    private readonly ManualResetEventSlim ready = new(false);
    private readonly Thread uiThread;
    private readonly WndProcDelegate wndProcDelegate;
    private readonly string windowClassName;

    private volatile string currentStatus;
    private IntPtr hwnd;
    private IntPtr titleLabelHwnd;
    private IntPtr statusLabelHwnd;
    private IntPtr progressHwnd;
    private IntPtr titleFont;
    private IntPtr bodyFont;
    private bool disposed;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private NativeProgressWindow(string title, string initialStatus)
    {
        this.title = title;
        currentStatus = initialStatus;
        windowClassName = $"ChargePilotSetupProgress_{Guid.NewGuid():N}";
        wndProcDelegate = WindowProc;

        uiThread = new Thread(RunMessageLoop)
        {
            IsBackground = true,
            Name = "ChargePilot.Setup.ProgressUI",
        };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();
        ready.Wait(TimeSpan.FromSeconds(3));
    }

    public static NativeProgressWindow? TryStart(string title, string initialStatus)
    {
        try
        {
            return new NativeProgressWindow(title, initialStatus);
        }
        catch
        {
            return null;
        }
    }

    public void UpdateStatus(string status)
    {
        if (disposed || string.IsNullOrWhiteSpace(status))
        {
            return;
        }

        currentStatus = status;
        IntPtr target = hwnd;
        if (target != IntPtr.Zero)
        {
            _ = PostMessageW(target, WmAppUpdateStatus, IntPtr.Zero, IntPtr.Zero);
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        IntPtr target = hwnd;
        if (target != IntPtr.Zero)
        {
            _ = PostMessageW(target, WmClose, IntPtr.Zero, IntPtr.Zero);
        }

        if (uiThread.IsAlive)
        {
            uiThread.Join(TimeSpan.FromSeconds(3));
        }

        ready.Dispose();
    }

    private void RunMessageLoop()
    {
        try
        {
            var icc = new InitCommonControlsExStruct
            {
                dwSize = (uint)Marshal.SizeOf<InitCommonControlsExStruct>(),
                dwICC = IccProgressClass,
            };
            _ = InitCommonControlsEx(ref icc);

            IntPtr hInstance = GetModuleHandleW(null);
            var wndClass = new WndClassExW
            {
                cbSize = (uint)Marshal.SizeOf<WndClassExW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProcDelegate),
                hInstance = hInstance,
                hCursor = LoadCursorW(IntPtr.Zero, new IntPtr(32512)), // IDC_ARROW
                hbrBackground = new IntPtr(ColorBtnFace + 1),
                lpszClassName = windowClassName,
            };

            if (RegisterClassExW(ref wndClass) == 0)
            {
                ready.Set();
                return;
            }

            uint dpi = GetSystemDpiSafe();
            int Scale(int px) => (int)Math.Round(px * (dpi / 96.0));

            int width = Scale(430);
            int height = Scale(148);
            (int x, int y) = GetCenteredPosition(width, height);

            hwnd = CreateWindowExW(
                WsExTopMost | WsExClientEdge,
                windowClassName,
                title,
                WsOverlapped | WsCaption | WsVisible,
                x,
                y,
                width,
                height,
                IntPtr.Zero,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
            {
                ready.Set();
                return;
            }

            int margin = Scale(20);
            int contentWidth = width - (margin * 2) - Scale(16);

            titleFont = CreateUiFont(dpi, 11, FwSemiBold);
            bodyFont = CreateUiFont(dpi, 9.5, FwNormal);

            titleLabelHwnd = CreateWindowExW(
                0,
                "STATIC",
                title,
                WsChild | WsVisible | SsLeftNoWordWrap | SsEndEllipsis,
                margin,
                Scale(16),
                contentWidth,
                Scale(24),
                hwnd,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            statusLabelHwnd = CreateWindowExW(
                0,
                "STATIC",
                currentStatus,
                WsChild | WsVisible | SsLeftNoWordWrap | SsEndEllipsis,
                margin,
                Scale(44),
                contentWidth,
                Scale(20),
                hwnd,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            progressHwnd = CreateWindowExW(
                0,
                "msctls_progress32",
                string.Empty,
                WsChild | WsVisible | PbsMarquee,
                margin,
                Scale(74),
                contentWidth,
                Scale(18),
                hwnd,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            if (titleFont != IntPtr.Zero && titleLabelHwnd != IntPtr.Zero)
            {
                _ = SendMessageW(titleLabelHwnd, WmSetFont, titleFont, new IntPtr(1));
            }

            if (bodyFont != IntPtr.Zero && statusLabelHwnd != IntPtr.Zero)
            {
                _ = SendMessageW(statusLabelHwnd, WmSetFont, bodyFont, new IntPtr(1));
            }

            if (progressHwnd != IntPtr.Zero)
            {
                _ = SendMessageW(progressHwnd, PbmSetMarquee, new IntPtr(1), new IntPtr(30));
            }

            _ = ShowWindow(hwnd, SwShow);
            _ = UpdateWindow(hwnd);
            ready.Set();

            while (GetMessageW(out Msg msg, IntPtr.Zero, 0, 0) > 0)
            {
                _ = TranslateMessage(ref msg);
                _ = DispatchMessageW(ref msg);
            }
        }
        finally
        {
            CleanupGdi();
            ready.Set();
        }
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmAppUpdateStatus:
                if (statusLabelHwnd != IntPtr.Zero)
                {
                    _ = SetWindowTextW(statusLabelHwnd, currentStatus);
                }

                return IntPtr.Zero;
            case WmClose:
                _ = DestroyWindow(hWnd);
                return IntPtr.Zero;
            case WmDestroy:
                PostQuitMessage(0);
                return IntPtr.Zero;
            default:
                return DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private void CleanupGdi()
    {
        if (titleFont != IntPtr.Zero)
        {
            _ = DeleteObject(titleFont);
            titleFont = IntPtr.Zero;
        }

        if (bodyFont != IntPtr.Zero)
        {
            _ = DeleteObject(bodyFont);
            bodyFont = IntPtr.Zero;
        }
    }

    private static uint GetSystemDpiSafe()
    {
        try
        {
            uint dpi = GetDpiForSystem();
            return dpi >= 96 ? dpi : 96;
        }
        catch
        {
            return 96;
        }
    }

    private static (int X, int Y) GetCenteredPosition(int width, int height)
    {
        if (SystemParametersInfoW(SpiGetWorkArea, 0, out Rect workArea, 0))
        {
            int x = workArea.Left + Math.Max(0, (workArea.Right - workArea.Left - width) / 2);
            int y = workArea.Top + Math.Max(0, (workArea.Bottom - workArea.Top - height) / 2);
            return (x, y);
        }

        return (200, 200);
    }

    private static IntPtr CreateUiFont(uint dpi, double pointSize, int weight)
    {
        int height = -(int)Math.Round(pointSize * dpi / 72.0);
        return CreateFontW(
            height,
            0,
            0,
            0,
            weight,
            0,
            0,
            0,
            DefaultCharset,
            0,
            0,
            ClearTypeQuality,
            0,
            "Segoe UI");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InitCommonControlsExStruct
    {
        public uint dwSize;
        public uint dwICC;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassExW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitCommonControlsEx(ref InitCommonControlsExStruct icc);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern ushort RegisterClassExW(ref WndClassExW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetMessageW(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr DispatchMessageW(ref Msg lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowTextW(IntPtr hWnd, string lpString);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForSystem();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, out Rect pvParam, uint fWinIni);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr CreateFontW(
        int cHeight,
        int cWidth,
        int cEscapement,
        int cOrientation,
        int cWeight,
        uint bItalic,
        uint bUnderline,
        uint bStrikeOut,
        uint iCharSet,
        uint iOutPrecision,
        uint iClipPrecision,
        uint iQuality,
        uint iPitchAndFamily,
        string pszFaceName);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);
}
