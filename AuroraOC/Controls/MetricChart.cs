using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace AuroraOC.Controls;

/// <summary>Lightweight real-time line chart with smooth curves, gradient area and auto-scaled axes.</summary>
public sealed class MetricChart : FrameworkElement
{
    private double[] _values = Array.Empty<double>();
    private Color _color = Color.FromRgb(0x22, 0xD3, 0xEE);
    private string _unit = "MHz";
    private string _format = "F0";
    private int _capacity = 70;

    private static readonly Brush AxisBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x58, 0x69, 0x7C)));
    private static readonly Brush GridTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x5C, 0x6E, 0x82)));
    private static readonly Pen GridPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)), 1)
    {
        DashStyle = new DashStyle(new double[] { 2, 5 }, 0)
    });

    private static T Freeze<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }

    public void SetSeries(IReadOnlyList<double> values, Color color, string unit, string format = "F0", int capacity = 70)
    {
        _values = values.ToArray();
        _color = color;
        _unit = unit;
        _format = format;
        _capacity = capacity;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 40 || h < 40) return;

        double left = 50, right = 14, top = 10, bottom = 24;
        var plot = new Rect(left, top, Math.Max(1, w - left - right), Math.Max(1, h - top - bottom));

        // ----- scale -----
        double lo, hi;
        if (_values.Length > 0)
        {
            lo = double.MaxValue;
            hi = double.MinValue;
            foreach (double v in _values)
            {
                if (v < lo) lo = v;
                if (v > hi) hi = v;
            }
            if (hi - lo < 0.0001)
            {
                double pad0 = Math.Max(1.0, Math.Abs(hi) * 0.04);
                lo -= pad0;
                hi += pad0;
            }
            double span0 = hi - lo;
            lo -= span0 * 0.15;
            hi += span0 * 0.15;
            double step = NiceStep((hi - lo) / 4);
            lo = Math.Floor(lo / step) * step;
            hi = Math.Ceiling(hi / step) * step;
            if (hi <= lo) hi = lo + step;
        }
        else
        {
            lo = 0;
            hi = 100;
        }

        int divisions = 4;
        double stepFinal = (hi - lo) / divisions;

        // ----- grid + y labels -----
        for (int i = 0; i <= divisions; i++)
        {
            double val = lo + i * stepFinal;
            double y = plot.Bottom - (i / (double)divisions) * plot.Height;
            dc.DrawLine(GridPen, new Point(plot.Left, y), new Point(plot.Right, y));

            string label = FormatAxis(val, stepFinal);
            var ft = MakeText(label, 10.5, GridTextBrush, FontWeights.Normal, "Segoe UI");
            dc.DrawText(ft, new Point(plot.Left - ft.Width - 8, y - ft.Height / 2));
        }

        // ----- x labels -----
        var xLeft = MakeText($"-{_capacity}s", 10.5, AxisBrush, FontWeights.Normal, "Segoe UI");
        dc.DrawText(xLeft, new Point(plot.Left, plot.Bottom + 6));
        var xNow = MakeText("现在", 10.5, AxisBrush, FontWeights.Normal, "Microsoft YaHei UI");
        dc.DrawText(xNow, new Point(plot.Right - xNow.Width, plot.Bottom + 6));

        if (_values.Length == 0)
        {
            var waiting = MakeText("等待采样数据…", 12.5, AxisBrush, FontWeights.Normal, "Microsoft YaHei UI");
            dc.DrawText(waiting, new Point(plot.Left + (plot.Width - waiting.Width) / 2, plot.Top + (plot.Height - waiting.Height) / 2));
            return;
        }

        // ----- points -----
        int n = _values.Length;
        int cap = Math.Max(_capacity, 2);
        var pts = new Point[n];
        double xStep = plot.Width / (cap - 1);
        for (int i = 0; i < n; i++)
        {
            double x = plot.Right - (n - 1 - i) * xStep;
            double y = plot.Bottom - (_values[i] - lo) / (hi - lo) * plot.Height;
            pts[i] = new Point(x, y);
        }

        dc.PushClip(new RectangleGeometry(plot));
        if (n >= 2)
        {
            Geometry lineGeo = BuildCurve(pts, false, plot.Bottom);
            Geometry areaGeo = BuildCurve(pts, true, plot.Bottom);

            var areaBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                MappingMode = BrushMappingMode.RelativeToBoundingBox
            };
            areaBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x50, _color.R, _color.G, _color.B), 0));
            areaBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x14, _color.R, _color.G, _color.B), 0.55));
            areaBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, _color.R, _color.G, _color.B), 1));
            areaBrush.Freeze();
            dc.DrawGeometry(areaBrush, null, areaGeo);

            var glowPen = new Pen(new SolidColorBrush(Color.FromArgb(0x3A, _color.R, _color.G, _color.B)), 7)
            {
                LineJoin = PenLineJoin.Round,
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            glowPen.Freeze();
            dc.DrawGeometry(null, glowPen, lineGeo);

            var linePen = new Pen(new SolidColorBrush(_color), 2.4)
            {
                LineJoin = PenLineJoin.Round,
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            linePen.Freeze();
            dc.DrawGeometry(null, linePen, lineGeo);
        }
        else
        {
            dc.DrawEllipse(new SolidColorBrush(_color), null, pts[0], 3, 3);
        }

        // ----- latest point marker -----
        Point last = pts[n - 1];
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(0x40, _color.R, _color.G, _color.B)), null, last, 9, 9);
        dc.DrawEllipse(Brushes.White, null, last, 4.2, 4.2);
        dc.DrawEllipse(new SolidColorBrush(_color), null, last, 2.2, 2.2);
        dc.Pop();
    }

    private Geometry BuildCurve(Point[] p, bool filled, double baselineY)
    {
        var geo = new StreamGeometry();
        using (StreamGeometryContext ctx = geo.Open())
        {
            if (filled)
            {
                ctx.BeginFigure(new Point(p[0].X, baselineY), true, true);
                ctx.LineTo(p[0], false, false);
            }
            else
            {
                ctx.BeginFigure(p[0], false, false);
            }

            int n = p.Length;
            for (int i = 0; i < n - 1; i++)
            {
                Point p0 = i == 0 ? p[0] : p[i - 1];
                Point p1 = p[i];
                Point p2 = p[i + 1];
                Point p3 = i + 2 < n ? p[i + 2] : p[n - 1];

                Point c1 = new(p1.X + (p2.X - p0.X) / 6.0, p1.Y + (p2.Y - p0.Y) / 6.0);
                Point c2 = new(p2.X - (p3.X - p1.X) / 6.0, p2.Y - (p3.Y - p1.Y) / 6.0);
                ctx.BezierTo(c1, c2, p2, true, true);
            }

            if (filled)
            {
                ctx.LineTo(new Point(p[n - 1].X, baselineY), false, false);
            }
        }
        geo.Freeze();
        return geo;
    }

    private FormattedText MakeText(string text, double size, Brush brush, FontWeight weight, string family)
    {
        return new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily(family), FontStyles.Normal, weight, FontStretches.Normal),
            size,
            brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }

    private string FormatAxis(double value, double step)
    {
        if (step >= 10) return value.ToString("F0", CultureInfo.InvariantCulture);
        if (step >= 1) return value.ToString(Math.Abs(value % 1) < 1e-6 ? "F0" : "F1", CultureInfo.InvariantCulture);
        return value.ToString("F2", CultureInfo.InvariantCulture);
    }

    private static double NiceStep(double raw)
    {
        if (raw <= 0 || double.IsNaN(raw) || double.IsInfinity(raw)) return 1;
        double exp = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double f = raw / exp;
        double nf = f <= 1 ? 1 : f <= 2 ? 2 : f <= 2.5 ? 2.5 : f <= 5 ? 5 : 10;
        return nf * exp;
    }
}
