using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using ChargePilot.Core;

namespace ChargePilot.App;

public enum TrayVisualState
{
    Neutral,
    Paused,
    Protected,
    Standard,
    Rapid,
    Attention,
    Failure,
}

/// <summary>
/// Renders crisp DPI-native Windows notification-area icons with transparent backgrounds,
/// taskbar-polarity contrast, and both color AND shape-distinct state badges so states
/// remain distinguishable at 16-32 px without relying on color alone.
/// </summary>
public static class TrayIconFactory
{
    private const int MaximumTooltipLength = 63;
    private const int SmCxSmIcon = 49;

    public static int GetSystemSmallIconSize()
    {
        try
        {
            int size = GetSystemMetrics(SmCxSmIcon);
            return Math.Clamp(size, 16, 64);
        }
        catch
        {
            return 32;
        }
    }

    public static TrayVisualState FromStatus(AgentStatusSnapshot? status, bool isConnected = true)
    {
        if (!isConnected)
        {
            return TrayVisualState.Attention;
        }

        if (status is null)
        {
            return TrayVisualState.Neutral;
        }

        if (status.StateIsFault() || status.HighChargeDangerActive)
        {
            return TrayVisualState.Failure;
        }

        if (!status.GuardianEnabled)
        {
            return TrayVisualState.Paused;
        }

        if (status.GuardianState is GuardianState.BoostingRapid or GuardianState.PreparingRapidBoost)
        {
            return TrayVisualState.Rapid;
        }

        if (status.GuardianState is GuardianState.BoostingStandard or GuardianState.PreparingStandardBoost)
        {
            return TrayVisualState.Standard;
        }

        if (status.Settings?.StartWithWindows == true && !status.StartupHealth.IsHealthy)
        {
            return TrayVisualState.Attention;
        }

        if (status.GuardianState is GuardianState.Starting or GuardianState.SecuringAtTarget or GuardianState.TelemetryUnknown
            || status.ChargePlateauDetected)
        {
            return TrayVisualState.Attention;
        }

        if (StatusFormatter.IsProtectedState(status))
        {
            return TrayVisualState.Protected;
        }

        return TrayVisualState.Neutral;
    }

    public static Icon Create(
        TrayVisualState state = TrayVisualState.Neutral,
        int pixelSize = 32,
        bool isLightTaskbar = false)
    {
        int size = Math.Clamp(pixelSize, 16, 64);
        using var bitmap = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.CompositingQuality = CompositingQuality.HighQuality;
        graphics.Clear(Color.Transparent);

        float s = size / 24f;
        Color accent = StateColor(state, isLightTaskbar);
        Color glyphContrast = isLightTaskbar ? Color.White : Color.FromArgb(14, 21, 30);

        // Crisp shield silhouette aligned to the 24x24 icon grid.
        using var shield = new GraphicsPath();
        shield.AddPolygon(new[]
        {
            new PointF(11.5f * s, 1.8f * s),
            new PointF(19.6f * s, 5.0f * s),
            new PointF(19.6f * s, 11.4f * s),
            new PointF(16.0f * s, 17.6f * s),
            new PointF(11.5f * s, 21.6f * s),
            new PointF(7.0f * s, 17.6f * s),
            new PointF(3.4f * s, 11.4f * s),
            new PointF(3.4f * s, 5.0f * s),
        });

        using var shieldFill = new SolidBrush(Color.FromArgb(isLightTaskbar ? 36 : 44, accent));
        graphics.FillPath(shieldFill, shield);

        float strokeWidth = Math.Max(1.6f, 2.0f * s);
        using var outline = new Pen(accent, strokeWidth) { LineJoin = LineJoin.Round };
        graphics.DrawPath(outline, shield);

        // Crisp inner battery-bar silhouette inside the shield.
        using var innerFill = new SolidBrush(accent);
        graphics.FillRectangle(innerFill, 9.0f * s, 7.6f * s, 5.0f * s, 7.8f * s);
        graphics.FillRectangle(innerFill, 10.4f * s, 6.2f * s, 2.2f * s, 1.4f * s);

        // Distinct bottom-right semantic badge (shape + color).
        if (state != TrayVisualState.Neutral)
        {
            float badgeDiameter = 10.6f * s;
            float badgeX = 12.6f * s;
            float badgeY = 12.6f * s;
            float cutoutPad = 1.2f * s;

            // Subtle dark/light halo separates badge cleanly from the shield stroke.
            using var haloBrush = new SolidBrush(isLightTaskbar ? Color.FromArgb(235, 245, 248, 252) : Color.FromArgb(235, 16, 22, 30));
            graphics.FillEllipse(
                haloBrush,
                badgeX - cutoutPad,
                badgeY - cutoutPad,
                badgeDiameter + (cutoutPad * 2f),
                badgeDiameter + (cutoutPad * 2f));

            using var badgeBrush = new SolidBrush(accent);
            graphics.FillEllipse(badgeBrush, badgeX, badgeY, badgeDiameter, badgeDiameter);

            DrawStateBadgeGlyph(graphics, state, badgeX, badgeY, badgeDiameter, s, glyphContrast);
        }

        IntPtr handle = bitmap.GetHicon();
        try
        {
            using var icon = Icon.FromHandle(handle);
            return (Icon)icon.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    public static string BuildTooltip(AgentStatusSnapshot? status, bool connected = true)
    {
        if (!connected || status is null)
        {
            return "ChargePilot \u00B7 Agent unavailable";
        }

        string battery = status.BatteryPercentage is int percentage
            ? $"{percentage}%"
            : "Battery unavailable";
        string power = status.AcState switch
        {
            AcPowerState.Connected => "AC",
            AcPowerState.Disconnected => "Battery",
            _ => "Power ?",
        };
        string activity = status.GuardianState switch
        {
            GuardianState.BoostingRapid => "Rapid boost",
            GuardianState.BoostingStandard => "Standard boost",
            _ when !status.GuardianEnabled => "Paused",
            _ => status.ChargingState switch
            {
                BatteryChargingState.Charging => "Charging",
                BatteryChargingState.NotCharging => "Not charging",
                _ => "State unknown",
            },
        };
        string mode = status.LastVerifiedMode?.DisplayName() ?? "Mode unknown";
        return Truncate($"ChargePilot \u00B7 {battery} \u00B7 {power} \u00B7 {activity} \u00B7 {mode}");
    }

    private static void DrawStateBadgeGlyph(
        Graphics graphics,
        TrayVisualState state,
        float x,
        float y,
        float diameter,
        float s,
        Color glyphColor)
    {
        float cx = x + (diameter / 2f);
        float cy = y + (diameter / 2f);
        float stroke = Math.Max(1.3f, 1.55f * s);
        using var pen = new Pen(glyphColor, stroke)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round,
        };
        using var fill = new SolidBrush(glyphColor);

        switch (state)
        {
            case TrayVisualState.Protected:
                graphics.DrawLines(pen, new[]
                {
                    new PointF(cx - (2.4f * s), cy + (0.2f * s)),
                    new PointF(cx - (0.6f * s), cy + (2.0f * s)),
                    new PointF(cx + (2.6f * s), cy - (1.8f * s)),
                });
                break;

            case TrayVisualState.Standard:
                graphics.DrawLine(pen, cx, cy + (2.3f * s), cx, cy - (2.1f * s));
                graphics.DrawLines(pen, new[]
                {
                    new PointF(cx - (2.0f * s), cy - (0.2f * s)),
                    new PointF(cx, cy - (2.2f * s)),
                    new PointF(cx + (2.0f * s), cy - (0.2f * s)),
                });
                break;

            case TrayVisualState.Rapid:
                graphics.DrawLines(pen, new[]
                {
                    new PointF(cx - (2.0f * s), cy - (0.2f * s)),
                    new PointF(cx, cy - (2.2f * s)),
                    new PointF(cx + (2.0f * s), cy - (0.2f * s)),
                });
                graphics.DrawLines(pen, new[]
                {
                    new PointF(cx - (2.0f * s), cy + (2.1f * s)),
                    new PointF(cx, cy + (0.1f * s)),
                    new PointF(cx + (2.0f * s), cy + (2.1f * s)),
                });
                break;

            case TrayVisualState.Paused:
                graphics.DrawLine(pen, cx - (1.3f * s), cy - (2.0f * s), cx - (1.3f * s), cy + (2.0f * s));
                graphics.DrawLine(pen, cx + (1.3f * s), cy - (2.0f * s), cx + (1.3f * s), cy + (2.0f * s));
                break;

            case TrayVisualState.Attention:
                graphics.DrawLine(pen, cx, cy - (2.4f * s), cx, cy + (0.4f * s));
                float dot = Math.Max(1.3f, 1.5f * s);
                graphics.FillEllipse(fill, cx - (dot / 2f), cy + (1.5f * s), dot, dot);
                break;

            case TrayVisualState.Failure:
                float r = 2.0f * s;
                graphics.DrawLine(pen, cx - r, cy - r, cx + r, cy + r);
                graphics.DrawLine(pen, cx + r, cy - r, cx - r, cy + r);
                break;
        }
    }

    private static string Truncate(string value) => value.Length <= MaximumTooltipLength
        ? value
        : value[..(MaximumTooltipLength - 1)] + "\u2026";

    private static Color StateColor(TrayVisualState state, bool isLightTaskbar) => (state, isLightTaskbar) switch
    {
        (TrayVisualState.Paused, true) => Color.FromArgb(95, 113, 138),
        (TrayVisualState.Paused, false) => Color.FromArgb(166, 178, 194),
        (TrayVisualState.Protected, true) => Color.FromArgb(20, 134, 78),
        (TrayVisualState.Protected, false) => Color.FromArgb(84, 206, 117),
        (TrayVisualState.Standard, true) => Color.FromArgb(23, 105, 232),
        (TrayVisualState.Standard, false) => Color.FromArgb(69, 148, 255),
        (TrayVisualState.Rapid, true) => Color.FromArgb(0, 138, 166),
        (TrayVisualState.Rapid, false) => Color.FromArgb(94, 215, 231),
        (TrayVisualState.Attention, true) => Color.FromArgb(209, 121, 0),
        (TrayVisualState.Attention, false) => Color.FromArgb(245, 184, 65),
        (TrayVisualState.Failure, true) => Color.FromArgb(199, 53, 66),
        (TrayVisualState.Failure, false) => Color.FromArgb(255, 92, 102),
        (_, true) => Color.FromArgb(23, 105, 232),
        (_, false) => Color.FromArgb(100, 165, 255),
    };

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
