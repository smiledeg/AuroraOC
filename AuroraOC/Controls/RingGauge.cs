using System.Windows;
using System.Windows.Media;

namespace AuroraOC.Controls;

/// <summary>Small circular arc gauge used for GPU temperature.</summary>
public sealed class RingGauge : FrameworkElement
{
    public double Value { get; set; }
    public double Maximum { get; set; } = 100;
    public double Thickness { get; set; } = 7;
    public Brush TrackBrush { get; set; } = new SolidColorBrush(Color.FromRgb(0x1B, 0x28, 0x36));
    public Brush RingBrush { get; set; } = new SolidColorBrush(Color.FromRgb(0x22, 0xD3, 0xEE));

    public void Set(double value, Brush ringBrush)
    {
        Value = value;
        RingBrush = ringBrush;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 8 || h < 8) return;

        double t = Thickness;
        double r = Math.Min(w, h) / 2.0 - t / 2.0 - 1;
        Point c = new(w / 2.0, h / 2.0);

        const double startDeg = 135;
        const double sweepDeg = 270;

        var trackPen = new Pen(TrackBrush, t) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        dc.DrawGeometry(null, trackPen, ArcGeometry(c, r, startDeg, sweepDeg));

        double frac = Maximum <= 0 ? 0 : Math.Clamp(Value / Maximum, 0, 1);
        if (frac > 0.004)
        {
            var ringPen = new Pen(RingBrush, t) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            dc.DrawGeometry(null, ringPen, ArcGeometry(c, r, startDeg, sweepDeg * frac));

            // Soft glow beneath the value arc.
            var glowPen = new Pen(RingBrush, t + 6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            if (RingBrush is SolidColorBrush sb)
            {
                glowPen.Brush = new SolidColorBrush(Color.FromArgb(0x30, sb.Color.R, sb.Color.G, sb.Color.B));
            }
            glowPen.Freeze();
            dc.DrawGeometry(null, glowPen, ArcGeometry(c, r, startDeg, sweepDeg * frac));
        }
    }

    private static Geometry ArcGeometry(Point c, double r, double startDeg, double sweepDeg)
    {
        Point start = PointOnCircle(c, r, startDeg);
        Point end = PointOnCircle(c, r, startDeg + sweepDeg);

        var geo = new StreamGeometry();
        using (StreamGeometryContext ctx = geo.Open())
        {
            ctx.BeginFigure(start, false, false);
            ctx.ArcTo(end, new Size(r, r), 0, sweepDeg > 180, SweepDirection.Clockwise, true, false);
        }
        geo.Freeze();
        return geo;
    }

    private static Point PointOnCircle(Point c, double r, double deg)
    {
        double rad = deg * Math.PI / 180.0;
        return new Point(c.X + r * Math.Cos(rad), c.Y + r * Math.Sin(rad));
    }
}
