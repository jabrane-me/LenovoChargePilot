using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using WpfPen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace ChargePilot.App;

/// <summary>
/// Purely visual circular battery indicator for the compact desktop widget.
/// Correctly draws a full 360-degree ellipse at 100% (avoiding WPF ArcTo zero-length
/// degeneracy) and renders a dashed ring when telemetry is unknown.
/// </summary>
public sealed class BatteryRing : FrameworkElement
{
    public static readonly DependencyProperty CurrentProperty = DependencyProperty.Register(
        nameof(Current),
        typeof(int?),
        typeof(BatteryRing),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush),
        typeof(Brush),
        typeof(BatteryRing),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ProgressBrushProperty = DependencyProperty.Register(
        nameof(ProgressBrush),
        typeof(Brush),
        typeof(BatteryRing),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness),
        typeof(double),
        typeof(BatteryRing),
        new FrameworkPropertyMetadata(9d, FrameworkPropertyMetadataOptions.AffectsRender));

    static BatteryRing()
    {
        SnapsToDevicePixelsProperty.OverrideMetadata(typeof(BatteryRing), new FrameworkPropertyMetadata(true));
    }

    public int? Current { get => (int?)GetValue(CurrentProperty); set => SetValue(CurrentProperty, value); }
    public Brush? TrackBrush { get => (Brush?)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush? ProgressBrush { get => (Brush?)GetValue(ProgressBrushProperty); set => SetValue(ProgressBrushProperty, value); }
    public double StrokeThickness { get => (double)GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }

    /// <summary>
    /// Builds the progress geometry for testing and rendering. Returns null for 0% or unknown,
    /// an EllipseGeometry for 100%, and a clockwise StreamGeometry arc for (0, 100).
    /// </summary>
    public static Geometry? BuildProgressGeometry(Point center, double radius, int? current)
    {
        if (current is not int value || radius <= 0)
        {
            return null;
        }

        double fraction = Math.Clamp(value, 0, 100) / 100d;
        if (fraction <= 0)
        {
            return null;
        }

        if (fraction >= 0.9999)
        {
            var fullCircle = new EllipseGeometry(center, radius, radius);
            fullCircle.Freeze();
            return fullCircle;
        }

        const double startAngle = -90d;
        double endAngle = startAngle + (360d * fraction);
        Point start = PointOnCircle(center, radius, startAngle);
        Point end = PointOnCircle(center, radius, endAngle);

        var arc = new StreamGeometry();
        using (StreamGeometryContext context = arc.Open())
        {
            context.BeginFigure(start, isFilled: false, isClosed: false);
            context.ArcTo(
                end,
                new Size(radius, radius),
                rotationAngle: 0,
                isLargeArc: fraction > 0.5,
                sweepDirection: SweepDirection.Clockwise,
                isStroked: true,
                isSmoothJoin: false);
        }

        arc.Freeze();
        return arc;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double dimension = double.IsInfinity(availableSize.Width) || double.IsInfinity(availableSize.Height)
            ? 124
            : Math.Min(availableSize.Width, availableSize.Height);
        return new Size(Math.Max(80, dimension), Math.Max(80, dimension));
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        double dimension = Math.Min(ActualWidth, ActualHeight);
        if (dimension <= 0)
        {
            return;
        }

        double thickness = Math.Max(4d, StrokeThickness);
        Point center = new(ActualWidth / 2d, ActualHeight / 2d);
        double radius = Math.Max(18d, (dimension / 2d) - (thickness / 2d) - 2d);

        var trackPen = new WpfPen(TrackBrush ?? Brushes.LightGray, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        if (Current is null)
        {
            trackPen.DashStyle = DashStyles.Dash;
            trackPen.Thickness = Math.Max(3d, thickness * 0.65);
        }

        trackPen.Freeze();
        drawingContext.DrawEllipse(null, trackPen, center, radius, radius);

        Geometry? progressGeometry = BuildProgressGeometry(center, radius, Current);
        if (progressGeometry is null)
        {
            return;
        }

        var progressPen = new WpfPen(ProgressBrush ?? Brushes.DodgerBlue, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        progressPen.Freeze();
        drawingContext.DrawGeometry(null, progressPen, progressGeometry);
    }

    private static Point PointOnCircle(Point center, double radius, double angle)
    {
        double radians = angle * Math.PI / 180d;
        return new Point(center.X + (radius * Math.Cos(radians)), center.Y + (radius * Math.Sin(radians)));
    }
}
