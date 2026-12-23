using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace ChargePilot.App;

/// <summary>
/// Scalable horizontal left-to-right battery graphic used by the popup hero.
/// Renders a clip-masked symmetric centered bolt so the charging indicator stays
/// razor-sharp at every charge level (0-100%) on both Light and Dark themes.
/// </summary>
public sealed class BatteryHeroIcon : FrameworkElement
{
    private static readonly StreamGeometry BoltGeometry = CreateBoltGeometry();

    public static readonly DependencyProperty CurrentProperty = DependencyProperty.Register(
        nameof(Current),
        typeof(int?),
        typeof(BatteryHeroIcon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeBrushProperty = DependencyProperty.Register(
        nameof(StrokeBrush),
        typeof(Brush),
        typeof(BatteryHeroIcon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillBrushProperty = DependencyProperty.Register(
        nameof(FillBrush),
        typeof(Brush),
        typeof(BatteryHeroIcon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackFillBrushProperty = DependencyProperty.Register(
        nameof(TrackFillBrush),
        typeof(Brush),
        typeof(BatteryHeroIcon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BoltOverFillBrushProperty = DependencyProperty.Register(
        nameof(BoltOverFillBrush),
        typeof(Brush),
        typeof(BatteryHeroIcon),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BoltOverEmptyBrushProperty = DependencyProperty.Register(
        nameof(BoltOverEmptyBrush),
        typeof(Brush),
        typeof(BatteryHeroIcon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowChargeIndicatorProperty = DependencyProperty.Register(
        nameof(ShowChargeIndicator),
        typeof(bool),
        typeof(BatteryHeroIcon),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    static BatteryHeroIcon()
    {
        SnapsToDevicePixelsProperty.OverrideMetadata(typeof(BatteryHeroIcon), new FrameworkPropertyMetadata(true));
    }

    public int? Current { get => (int?)GetValue(CurrentProperty); set => SetValue(CurrentProperty, value); }
    public Brush? StrokeBrush { get => (Brush?)GetValue(StrokeBrushProperty); set => SetValue(StrokeBrushProperty, value); }
    public Brush? FillBrush { get => (Brush?)GetValue(FillBrushProperty); set => SetValue(FillBrushProperty, value); }
    public Brush? TrackFillBrush { get => (Brush?)GetValue(TrackFillBrushProperty); set => SetValue(TrackFillBrushProperty, value); }
    public Brush? BoltOverFillBrush { get => (Brush?)GetValue(BoltOverFillBrushProperty); set => SetValue(BoltOverFillBrushProperty, value); }
    public Brush? BoltOverEmptyBrush { get => (Brush?)GetValue(BoltOverEmptyBrushProperty); set => SetValue(BoltOverEmptyBrushProperty, value); }
    public bool ShowChargeIndicator { get => (bool)GetValue(ShowChargeIndicatorProperty); set => SetValue(ShowChargeIndicatorProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(92, 46);

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        const double designWidth = 92d;
        const double designHeight = 46d;
        double scale = Math.Min(ActualWidth / designWidth, ActualHeight / designHeight);
        if (scale <= 0)
        {
            return;
        }

        double offsetX = (ActualWidth - (designWidth * scale)) / 2d;
        double offsetY = (ActualHeight - (designHeight * scale)) / 2d;

        var transform = new TransformGroup();
        transform.Children.Add(new ScaleTransform(scale, scale));
        transform.Children.Add(new TranslateTransform(offsetX, offsetY));
        transform.Freeze();
        drawingContext.PushTransform(transform);

        const double bodyX = 2d;
        const double bodyY = 4d;
        const double bodyWidth = 82d;
        const double bodyHeight = 38d;
        const double terminalWidth = 5d;
        const double terminalHeight = 14d;

        Brush strokeBrush = StrokeBrush ?? Brushes.Gray;
        Brush fillBrush = FillBrush ?? Brushes.DodgerBlue;
        Brush trackFill = TrackFillBrush ?? Brushes.Transparent;
        Brush boltOverFill = BoltOverFillBrush ?? Brushes.White;
        Brush boltOverEmpty = BoltOverEmptyBrush ?? fillBrush;

        var outlinePen = new Pen(strokeBrush, 1.8);
        outlinePen.Freeze();

        Rect bodyRect = new(bodyX, bodyY, bodyWidth, bodyHeight);
        drawingContext.DrawRoundedRectangle(trackFill, outlinePen, bodyRect, 7, 7);

        double terminalX = bodyX + bodyWidth + 0.5;
        double terminalY = bodyY + ((bodyHeight - terminalHeight) / 2d);
        drawingContext.DrawRoundedRectangle(
            strokeBrush,
            null,
            new Rect(terminalX, terminalY, terminalWidth, terminalHeight),
            2,
            2);

        double innerX = bodyX + 4d;
        double innerY = bodyY + 4d;
        double innerWidth = bodyWidth - 8d;
        double innerHeight = bodyHeight - 8d;
        double fillWidth = Current is int current
            ? innerWidth * (Math.Clamp(current, 0, 100) / 100d)
            : 0d;

        if (Current is null)
        {
            var dashPen = new Pen(strokeBrush, 1.3) { DashStyle = DashStyles.Dash };
            dashPen.Freeze();
            drawingContext.DrawLine(
                dashPen,
                new Point(innerX + 8, bodyY + (bodyHeight / 2d)),
                new Point(innerX + innerWidth - 8, bodyY + (bodyHeight / 2d)));
        }
        else if (fillWidth > 0)
        {
            var innerClip = new RectangleGeometry(new Rect(innerX, innerY, innerWidth, innerHeight), 4, 4);
            innerClip.Freeze();
            drawingContext.PushClip(innerClip);
            drawingContext.DrawRectangle(fillBrush, null, new Rect(innerX, innerY, fillWidth, innerHeight));
            drawingContext.Pop();
        }

        if (ShowChargeIndicator)
        {
            // Dual clip-masked draw: guarantees high contrast whether the battery
            // is 10% full, 50% full (split down the middle of the bolt), or 100% full!
            if (fillWidth > 0)
            {
                var filledClip = new RectangleGeometry(new Rect(innerX, innerY, fillWidth, innerHeight));
                filledClip.Freeze();
                drawingContext.PushClip(filledClip);
                drawingContext.DrawGeometry(boltOverFill, null, BoltGeometry);
                drawingContext.Pop();
            }

            double remainingWidth = innerWidth - fillWidth;
            if (remainingWidth > 0)
            {
                var emptyClip = new RectangleGeometry(new Rect(innerX + fillWidth, innerY, remainingWidth, innerHeight));
                emptyClip.Freeze();
                drawingContext.PushClip(emptyClip);
                drawingContext.DrawGeometry(boltOverEmpty, null, BoltGeometry);
                drawingContext.Pop();
            }
        }

        drawingContext.Pop();
    }

    private static StreamGeometry CreateBoltGeometry()
    {
        // Symmetric lightning bolt centered cleanly at (43, 23) inside bodyRect (x=2..84, y=4..42).
        var geometry = new StreamGeometry();
        using (StreamGeometryContext context = geometry.Open())
        {
            context.BeginFigure(new Point(45.2, 12.2), true, true);
            context.LineTo(new Point(37.4, 24.0), true, false);
            context.LineTo(new Point(42.6, 24.0), true, false);
            context.LineTo(new Point(40.8, 33.8), true, false);
            context.LineTo(new Point(48.6, 22.0), true, false);
            context.LineTo(new Point(43.4, 22.0), true, false);
        }

        geometry.Freeze();
        return geometry;
    }
}
