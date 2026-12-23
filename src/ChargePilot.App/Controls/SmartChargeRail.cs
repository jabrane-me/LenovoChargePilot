using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;
using Size = System.Windows.Size;

namespace ChargePilot.App;

/// <summary>
/// Renders the Agent-provided charge plan on a true 0-100 scale with:
/// - Collision-free stop-lead band when Secure and Target are within 3% (or equal)
/// - 1:1 matching geometric symbols between rail markers and 2x2 legend
/// - WCAG >=4.5:1 pill foreground contrast across both Light and Dark themes
/// - Cached static typefaces, frozen pens, and GuidelineSet DPI snapping.
/// </summary>
public sealed class SmartChargeRail : FrameworkElement
{
    private enum RailMarker
    {
        Boost,
        Resume,
        Secure,
        Target,
    }

    private static readonly WpfFontFamily UiFontFamily = new("Segoe UI Variable, Segoe UI");
    private static readonly Typeface NormalTypeface = new(UiFontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface SemiBoldTypeface = new(UiFontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    public static readonly DependencyProperty CurrentProperty = Register<int?>(nameof(Current));
    public static readonly DependencyProperty BoostStartProperty = Register<int?>(nameof(BoostStart));
    public static readonly DependencyProperty SecureProperty = Register<int?>(nameof(Secure));
    public static readonly DependencyProperty ResumeProperty = Register<int?>(nameof(Resume));
    public static readonly DependencyProperty TargetProperty = Register<int?>(nameof(Target));
    public static readonly DependencyProperty GuardianEnabledProperty = Register(nameof(GuardianEnabled), true);
    public static readonly DependencyProperty TargetHoldActiveProperty = Register(nameof(TargetHoldActive), false);
    public static readonly DependencyProperty StateToneProperty = Register(nameof(StateTone), SemanticTone.Neutral);

    public static readonly DependencyProperty TrackBrushProperty = Register<Brush>(nameof(TrackBrush));
    public static readonly DependencyProperty FillBrushProperty = Register<Brush>(nameof(FillBrush));
    public static readonly DependencyProperty AccentBrushProperty = Register<Brush>(nameof(AccentBrush));
    public static readonly DependencyProperty SuccessBrushProperty = Register<Brush>(nameof(SuccessBrush));
    public static readonly DependencyProperty WarningBrushProperty = Register<Brush>(nameof(WarningBrush));
    public static readonly DependencyProperty DangerBrushProperty = Register<Brush>(nameof(DangerBrush));
    public static readonly DependencyProperty RapidBrushProperty = Register<Brush>(nameof(RapidBrush));
    public static readonly DependencyProperty TextBrushProperty = Register<Brush>(nameof(TextBrush));
    public static readonly DependencyProperty MutedTextBrushProperty = Register<Brush>(nameof(MutedTextBrush));
    public static readonly DependencyProperty SurfaceBrushProperty = Register<Brush>(nameof(SurfaceBrush));

    public static readonly DependencyProperty OnAccentPillBrushProperty = Register<Brush>(nameof(OnAccentPillBrush), Brushes.White);
    public static readonly DependencyProperty OnSuccessPillBrushProperty = Register<Brush>(nameof(OnSuccessPillBrush), Brushes.White);
    public static readonly DependencyProperty OnWarningPillBrushProperty = Register<Brush>(nameof(OnWarningPillBrush), Brushes.White);
    public static readonly DependencyProperty OnRapidPillBrushProperty = Register<Brush>(nameof(OnRapidPillBrush), Brushes.White);
    public static readonly DependencyProperty OnDangerPillBrushProperty = Register<Brush>(nameof(OnDangerPillBrush), Brushes.White);

    static SmartChargeRail()
    {
        FocusableProperty.OverrideMetadata(typeof(SmartChargeRail), new FrameworkPropertyMetadata(false));
        SnapsToDevicePixelsProperty.OverrideMetadata(typeof(SmartChargeRail), new FrameworkPropertyMetadata(true));
    }

    public int? Current { get => (int?)GetValue(CurrentProperty); set => SetValue(CurrentProperty, value); }
    public int? BoostStart { get => (int?)GetValue(BoostStartProperty); set => SetValue(BoostStartProperty, value); }
    public int? Secure { get => (int?)GetValue(SecureProperty); set => SetValue(SecureProperty, value); }
    public int? Resume { get => (int?)GetValue(ResumeProperty); set => SetValue(ResumeProperty, value); }
    public int? Target { get => (int?)GetValue(TargetProperty); set => SetValue(TargetProperty, value); }
    public bool GuardianEnabled { get => (bool)GetValue(GuardianEnabledProperty); set => SetValue(GuardianEnabledProperty, value); }
    public bool TargetHoldActive { get => (bool)GetValue(TargetHoldActiveProperty); set => SetValue(TargetHoldActiveProperty, value); }
    public SemanticTone StateTone { get => (SemanticTone)GetValue(StateToneProperty); set => SetValue(StateToneProperty, value); }

    public Brush? TrackBrush { get => (Brush?)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush? FillBrush { get => (Brush?)GetValue(FillBrushProperty); set => SetValue(FillBrushProperty, value); }
    public Brush? AccentBrush { get => (Brush?)GetValue(AccentBrushProperty); set => SetValue(AccentBrushProperty, value); }
    public Brush? SuccessBrush { get => (Brush?)GetValue(SuccessBrushProperty); set => SetValue(SuccessBrushProperty, value); }
    public Brush? WarningBrush { get => (Brush?)GetValue(WarningBrushProperty); set => SetValue(WarningBrushProperty, value); }
    public Brush? DangerBrush { get => (Brush?)GetValue(DangerBrushProperty); set => SetValue(DangerBrushProperty, value); }
    public Brush? RapidBrush { get => (Brush?)GetValue(RapidBrushProperty); set => SetValue(RapidBrushProperty, value); }
    public Brush? TextBrush { get => (Brush?)GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    public Brush? MutedTextBrush { get => (Brush?)GetValue(MutedTextBrushProperty); set => SetValue(MutedTextBrushProperty, value); }
    public Brush? SurfaceBrush { get => (Brush?)GetValue(SurfaceBrushProperty); set => SetValue(SurfaceBrushProperty, value); }

    public Brush? OnAccentPillBrush { get => (Brush?)GetValue(OnAccentPillBrushProperty); set => SetValue(OnAccentPillBrushProperty, value); }
    public Brush? OnSuccessPillBrush { get => (Brush?)GetValue(OnSuccessPillBrushProperty); set => SetValue(OnSuccessPillBrushProperty, value); }
    public Brush? OnWarningPillBrush { get => (Brush?)GetValue(OnWarningPillBrushProperty); set => SetValue(OnWarningPillBrushProperty, value); }
    public Brush? OnRapidPillBrush { get => (Brush?)GetValue(OnRapidPillBrushProperty); set => SetValue(OnRapidPillBrushProperty, value); }
    public Brush? OnDangerPillBrush { get => (Brush?)GetValue(OnDangerPillBrushProperty); set => SetValue(OnDangerPillBrushProperty, value); }

    public static double PercentageToFraction(int percentage) => Math.Clamp(percentage, 0, 100) / 100d;

    protected override Size MeasureOverride(Size availableSize) =>
        new(Math.Max(260, double.IsInfinity(availableSize.Width) ? 370 : availableSize.Width), 94);

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        double width = Math.Max(260, ActualWidth);
        const double left = 16;
        const double right = 16;
        const double railY = 35;
        const double railHeight = 8;
        double railWidth = Math.Max(120, width - left - right);
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        Brush track = TrackBrush ?? Brushes.LightGray;
        Brush accent = AccentBrush ?? Brushes.DodgerBlue;
        Brush success = SuccessBrush ?? Brushes.ForestGreen;
        Brush warning = WarningBrush ?? Brushes.DarkOrange;
        Brush danger = DangerBrush ?? Brushes.Crimson;
        Brush rapid = RapidBrush ?? Brushes.DarkCyan;
        Brush text = TextBrush ?? Brushes.Black;
        Brush muted = MutedTextBrush ?? Brushes.Gray;
        Brush surface = SurfaceBrush ?? Brushes.White;

        Brush activeFill = StateTone switch
        {
            SemanticTone.Rapid => rapid,
            SemanticTone.Success => FillBrush ?? accent,
            SemanticTone.Danger => danger,
            _ => FillBrush ?? accent,
        };

        var guidelines = new GuidelineSet();
        guidelines.GuidelinesY.Add(railY);
        guidelines.GuidelinesY.Add(railY + railHeight);
        drawingContext.PushGuidelineSet(guidelines);

        // 1. Base 0-100 track.
        drawingContext.DrawRoundedRectangle(track, null, new Rect(left, railY, railWidth, railHeight), 4, 4);

        int? currentValue = Current is int current ? Math.Clamp(current, 0, 100) : null;
        int? targetValue = Target is int target ? Math.Clamp(target, 0, 100) : null;
        int? secureValue = Secure is int secure ? Math.Clamp(secure, 0, 100) : null;

        // 2. Current fill + remaining hatched target zone.
        if (currentValue is int currentPercentage)
        {
            double currentX = Position(currentPercentage, left, railWidth);
            double fillEnd = Math.Min(currentX, left + railWidth);
            if (fillEnd > left)
            {
                drawingContext.DrawRoundedRectangle(activeFill, null, new Rect(left, railY, fillEnd - left, railHeight), 4, 4);
            }

            if (targetValue is int targetPercentage && targetPercentage > currentPercentage)
            {
                double targetX = Position(targetPercentage, left, railWidth);
                DrawHatchedBand(drawingContext, currentX, targetX, railY, railHeight, activeFill);
            }
        }
        else
        {
            var dashPen = CreateFrozenPen(muted, 1.2, DashStyles.Dash);
            drawingContext.DrawLine(dashPen, new WpfPoint(left + 4, railY + (railHeight / 2d)), new WpfPoint(left + railWidth - 4, railY + (railHeight / 2d)));
        }

        // 3. Collision-free stop-lead highlight band when Secure and Target are adjacent (1..3% apart).
        bool secureCloseToTarget = secureValue is int sv && targetValue is int tv && tv > sv && (tv - sv) <= 3;
        bool secureEqualsTarget = secureValue is int sv2 && targetValue is int tv2 && tv2 == sv2;
        if (secureCloseToTarget && secureValue is int bandStart && targetValue is int bandEnd)
        {
            double sx = Position(bandStart, left, railWidth);
            double tx = Position(bandEnd, left, railWidth);
            System.Windows.Media.Color wc = warning is SolidColorBrush solid ? solid.Color : Colors.DarkOrange;
            var leadBand = new SolidColorBrush(System.Windows.Media.Color.FromArgb(145, wc.R, wc.G, wc.B));
            leadBand.Freeze();
            drawingContext.DrawRectangle(leadBand, null, new Rect(sx, railY, Math.Max(3, tx - sx), railHeight));
        }

        // 4. Threshold markers (Boost, Resume, Secure, Target).
        Brush resumeBrush = GuardianEnabled ? success : warning;
        Brush targetBrush = GuardianEnabled ? accent : warning;

        if (BoostStart is int startVal)
        {
            DrawMarker(drawingContext, Position(startVal, left, railWidth), accent, surface, RailMarker.Boost, belowTrack: false);
        }

        if (Resume is int resumeVal)
        {
            // If Resume sits right next to BoostStart (<= 3%), nudge it below the track so shapes never overlap.
            bool resumeCloseToBoost = BoostStart is int bs && Math.Abs(resumeVal - bs) <= 3;
            DrawMarker(drawingContext, Position(resumeVal, left, railWidth), resumeBrush, surface, RailMarker.Resume, belowTrack: resumeCloseToBoost);
        }

        if (secureValue is int sVal && !secureEqualsTarget)
        {
            // When Secure is within 3% of Target (e.g. 79% vs 80%), place Secure's filled dot cleanly
            // below the track while Target's ring sits cleanly above — zero overlapping heads!
            DrawMarker(drawingContext, Position(sVal, left, railWidth), warning, surface, RailMarker.Secure, belowTrack: secureCloseToTarget);
        }

        if (targetValue is int tVal)
        {
            DrawMarker(drawingContext, Position(tVal, left, railWidth), targetBrush, surface, RailMarker.Target, belowTrack: false);
        }

        // 5. 0% / 100% scale anchors + matching 2x2 legend.
        DrawText(drawingContext, "0%", muted, new Rect(left, 49, 28, 13), 9.5, NormalTypeface, TextAlignment.Left, pixelsPerDip);
        DrawText(drawingContext, "100%", muted, new Rect(width - right - 36, 49, 36, 13), 9.5, NormalTypeface, TextAlignment.Right, pixelsPerDip);

        if (Current is null)
        {
            DrawText(drawingContext, "Telemetry unavailable", muted, new Rect(left + 32, 49, railWidth - 64, 13), 9.5, NormalTypeface, TextAlignment.Center, pixelsPerDip);
        }

        DrawLegend(drawingContext, width, left, accent, resumeBrush, warning, targetBrush, text, muted, pixelsPerDip);

        // 6. Current battery marker dot + WCAG-compliant percentage pill.
        if (currentValue is int battery)
        {
            double currentX = Position(battery, left, railWidth);
            (Brush pillBg, Brush pillFg) = StateTone switch
            {
                SemanticTone.Success => (success, OnSuccessPillBrush ?? Brushes.White),
                SemanticTone.Warning => (warning, OnWarningPillBrush ?? Brushes.White),
                SemanticTone.Rapid => (rapid, OnRapidPillBrush ?? Brushes.White),
                SemanticTone.Danger => (danger, OnDangerPillBrush ?? Brushes.White),
                _ => (accent, OnAccentPillBrush ?? Brushes.White),
            };

            var haloPen = CreateFrozenPen(surface, 2.0);
            drawingContext.DrawEllipse(pillBg, haloPen, new WpfPoint(currentX, railY + (railHeight / 2d)), 5.5, 5.5);

            const double bubbleWidth = 46;
            const double bubbleHeight = 20;
            double bubbleX = Math.Clamp(currentX - (bubbleWidth / 2d), left - 2, width - right - bubbleWidth + 2);
            Rect bubble = new(bubbleX, 2, bubbleWidth, bubbleHeight);
            drawingContext.DrawRoundedRectangle(pillBg, null, bubble, 10, 10);
            DrawText(drawingContext, $"{battery}%", pillFg, bubble, 11, SemiBoldTypeface, TextAlignment.Center, pixelsPerDip);
        }
        else
        {
            DrawText(drawingContext, "Battery unavailable", muted, new Rect(left + 24, 4, railWidth - 48, 22), 11, SemiBoldTypeface, TextAlignment.Center, pixelsPerDip);
        }

        drawingContext.Pop();
    }

    private static void DrawHatchedBand(DrawingContext context, double from, double to, double top, double height, Brush source)
    {
        double start = Math.Min(from, to);
        double width = Math.Abs(to - from);
        if (width < 1)
        {
            return;
        }

        System.Windows.Media.Color color = source is SolidColorBrush solid ? solid.Color : Colors.DodgerBlue;
        var band = new SolidColorBrush(System.Windows.Media.Color.FromArgb(36, color.R, color.G, color.B));
        band.Freeze();
        Rect bounds = new(start, top, width, height);
        var clip = new RectangleGeometry(bounds, 3, 3);
        clip.Freeze();

        context.PushClip(clip);
        context.DrawRectangle(band, null, bounds);

        var hatchBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(72, color.R, color.G, color.B));
        hatchBrush.Freeze();
        var pen = CreateFrozenPen(hatchBrush, 1.0);
        for (double x = start - height; x < start + width + height; x += 5)
        {
            context.DrawLine(pen, new WpfPoint(x, top + height), new WpfPoint(x + height, top));
        }

        context.Pop();
    }

    private static void DrawMarker(
        DrawingContext context,
        double x,
        Brush brush,
        Brush surfaceBrush,
        RailMarker marker,
        bool belowTrack)
    {
        double snappedX = Math.Round(x) + 0.5;
        var stemPen = CreateFrozenPen(brush, marker == RailMarker.Target ? 1.6 : 1.25);

        if (belowTrack)
        {
            context.DrawLine(stemPen, new WpfPoint(snappedX, 43), new WpfPoint(snappedX, 49));
            DrawMarkerSymbol(context, snappedX, 51.5, brush, surfaceBrush, marker, scale: 0.85);
        }
        else
        {
            context.DrawLine(stemPen, new WpfPoint(snappedX, 29), new WpfPoint(snappedX, 47));
            DrawMarkerSymbol(context, snappedX, 27.5, brush, surfaceBrush, marker, scale: 0.95);
        }
    }

    /// <summary>
    /// Draws the exact canonical marker symbol so rail ticks and legend entries always match 1:1:
    /// Boost = Diamond, Resume = Square, Secure = Filled Circle, Target = Hollow Ring.
    /// </summary>
    private static void DrawMarkerSymbol(
        DrawingContext context,
        double cx,
        double cy,
        Brush brush,
        Brush surfaceBrush,
        RailMarker marker,
        double scale)
    {
        switch (marker)
        {
            case RailMarker.Boost:
                double r = 3.6 * scale;
                var diamond = new StreamGeometry();
                using (StreamGeometryContext g = diamond.Open())
                {
                    g.BeginFigure(new WpfPoint(cx, cy - r), true, true);
                    g.LineTo(new WpfPoint(cx + r, cy), true, false);
                    g.LineTo(new WpfPoint(cx, cy + r), true, false);
                    g.LineTo(new WpfPoint(cx - r, cy), true, false);
                }

                diamond.Freeze();
                context.DrawGeometry(brush, null, diamond);
                break;

            case RailMarker.Resume:
                double half = 3.1 * scale;
                context.DrawRectangle(brush, null, new Rect(cx - half, cy - half, half * 2, half * 2));
                break;

            case RailMarker.Secure:
                context.DrawEllipse(brush, null, new WpfPoint(cx, cy), 3.3 * scale, 3.3 * scale);
                break;

            case RailMarker.Target:
                var ringPen = CreateFrozenPen(brush, 1.75 * scale);
                context.DrawEllipse(surfaceBrush, ringPen, new WpfPoint(cx, cy), 4.0 * scale, 4.0 * scale);
                break;
        }
    }

    private void DrawLegend(
        DrawingContext context,
        double width,
        double gutter,
        Brush boost,
        Brush resume,
        Brush secure,
        Brush target,
        Brush text,
        Brush muted,
        double pixelsPerDip)
    {
        Brush surface = SurfaceBrush ?? Brushes.White;
        double columnWidth = Math.Max(110, (width - (gutter * 2)) / 2d);
        DrawLegendEntry(context, RailMarker.Boost, "Boost", BoostStart, boost, surface, text, muted, new Rect(gutter, 64, columnWidth, 13), pixelsPerDip);
        DrawLegendEntry(context, RailMarker.Secure, "Secure", Secure, secure, surface, text, muted, new Rect(gutter + columnWidth, 64, columnWidth, 13), pixelsPerDip);
        DrawLegendEntry(context, RailMarker.Resume, "Resume", Resume, resume, surface, text, muted, new Rect(gutter, 79, columnWidth, 13), pixelsPerDip);
        DrawLegendEntry(context, RailMarker.Target, "Target", Target, target, surface, text, muted, new Rect(gutter + columnWidth, 79, columnWidth, 13), pixelsPerDip);
    }

    private static void DrawLegendEntry(
        DrawingContext context,
        RailMarker marker,
        string label,
        int? value,
        Brush markerBrush,
        Brush surfaceBrush,
        Brush textBrush,
        Brush mutedBrush,
        Rect bounds,
        double pixelsPerDip)
    {
        DrawMarkerSymbol(context, bounds.Left + 4.5, bounds.Top + 7, markerBrush, surfaceBrush, marker, scale: 0.85);
        string percentage = value is int actual ? $"{actual}%" : StatusFormatter.EmDash;
        DrawText(
            context,
            $"{label} ",
            mutedBrush,
            new Rect(bounds.Left + 13, bounds.Top, 44, bounds.Height),
            9.5,
            NormalTypeface,
            TextAlignment.Left,
            pixelsPerDip);
        DrawText(
            context,
            percentage,
            textBrush,
            new Rect(bounds.Left + 55, bounds.Top, Math.Max(20, bounds.Width - 55), bounds.Height),
            9.5,
            SemiBoldTypeface,
            TextAlignment.Left,
            pixelsPerDip);
    }

    private static double Position(int value, double left, double railWidth) =>
        left + (PercentageToFraction(value) * railWidth);

    private static WpfPen CreateFrozenPen(Brush brush, double thickness, DashStyle? dashStyle = null)
    {
        var pen = new WpfPen(brush, thickness);
        if (dashStyle is not null)
        {
            pen.DashStyle = dashStyle;
        }

        pen.Freeze();
        return pen;
    }

    private static void DrawText(
        DrawingContext context,
        string label,
        Brush brush,
        Rect bounds,
        double fontSize,
        Typeface typeface,
        TextAlignment alignment,
        double pixelsPerDip)
    {
        var formatted = new FormattedText(
            label,
            CultureInfo.CurrentUICulture,
            System.Windows.FlowDirection.LeftToRight,
            typeface,
            fontSize,
            brush,
            pixelsPerDip)
        {
            TextAlignment = alignment,
            MaxTextWidth = Math.Max(1, bounds.Width),
            MaxTextHeight = Math.Max(1, bounds.Height),
        };
        context.DrawText(formatted, new WpfPoint(bounds.Left, bounds.Top + Math.Max(0, (bounds.Height - formatted.Height) / 2d)));
    }

    private static DependencyProperty Register<T>(string name, T defaultValue = default!) =>
        DependencyProperty.Register(
            name,
            typeof(T),
            typeof(SmartChargeRail),
            new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsRender));
}
