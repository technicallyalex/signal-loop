using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;

internal sealed class PhosphorPlot : FrameworkElement
{
    private const int HorizontalDivisions = 10, VerticalDivisions = 8, Subdivisions = 5;
    private const int Attempts = 12;
    private static readonly Typeface ScaleFont = new Typeface("Consolas");
    private static readonly Palette Dark = new Palette(
        Color.FromRgb(225, 255, 175), Color.FromRgb(133, 246, 117),
        Color.FromRgb(51, 98, 68), Color.FromRgb(83, 140, 95), Color.FromRgb(181, 218, 164),
        Color.FromRgb(19, 47, 30), Color.FromRgb(5, 19, 13), false);
    private static readonly Palette Light = new Palette(
        Color.FromRgb(24, 89, 52), Color.FromRgb(52, 150, 78),
        Color.FromRgb(167, 188, 149), Color.FromRgb(117, 147, 106), Color.FromRgb(55, 88, 49),
        Color.FromRgb(242, 247, 226), Color.FromRgb(216, 229, 199), true);
    private Palette palette = Dark;
    private double?[] history = new double?[0];
    internal bool IncludeStart { get; set; }

    private sealed class Palette
    {
        internal readonly Pen Grid, Axis, Trace, InnerGlow, OuterGlow, Raster, LeadIn;
        internal readonly Brush Marker, Halo, Ink, Glass;

        internal Palette(Color core, Color glow, Color grid, Color axis, Color ink, Color center, Color edge, bool light)
        {
            Grid = FixedPen(grid, .65);
            Axis = FixedPen(axis, .8);
            Trace = FixedPen(core, 1.35);
            InnerGlow = FixedPen(WithAlpha(glow, light ? (byte)60 : (byte)97), 3.7);
            OuterGlow = FixedPen(WithAlpha(glow, light ? (byte)26 : (byte)40), 7);
            Raster = FixedPen(Color.FromArgb(light ? (byte)12 : (byte)30, 6, 22, 12), .65);
            var leadIn = new Pen(FixedBrush(WithAlpha(core, 170)), 1.2) { DashStyle = DashStyles.Dash };
            leadIn.Freeze();
            LeadIn = leadIn;
            Marker = FixedBrush(core);
            Halo = FixedBrush(WithAlpha(glow, light ? (byte)58 : (byte)92));
            Ink = FixedBrush(ink);
            var face = new RadialGradientBrush(center, edge) {
                Center = new Point(.46, .43), GradientOrigin = new Point(.46, .43), RadiusX = .68, RadiusY = .8
            };
            face.Freeze();
            Glass = face;
        }
    }

    internal void UseLightTheme(bool light)
    {
        palette = light ? Light : Dark;
        InvalidateVisual();
    }

    internal void Show(double?[] recent)
    {
        history = recent;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 100 || ActualHeight < 40) return;
        var glass = new Rect(0, 0, ActualWidth, ActualHeight);
        var grid = new Rect(9, 11, ActualWidth - 56, ActualHeight - 22);
        dc.DrawRoundedRectangle(palette.Glass, null, glass, 5, 5);
        dc.PushClip(new RectangleGeometry(glass, 5, 5));
        for (double y = 3; y < ActualHeight; y += 4)
            dc.DrawLine(palette.Raster, new Point(0, y), new Point(grid.Right + 4, y));
        DrawGraticule(dc, grid);

        var values = history.Where(value => value.HasValue).Select(value => value.Value).ToArray();
        if (values.Length > 0)
        {
            double peak = values.Max();
            double step = peak <= 10 ? 2 : 10;
            double high = Math.Max(step, step * Math.Ceiling(peak * 1.10 / step));
            var samples = history.Select((value, index) => value.HasValue
                ? new Point?(new Point(grid.Left + (Attempts - history.Length + index) * grid.Width / (Attempts - 1),
                    grid.Bottom - grid.Height * value.Value / high))
                : null).ToArray();
            dc.PushClip(new RectangleGeometry(new Rect(grid.Left - 5, grid.Top - 5, grid.Width + 10, grid.Height + 10)));
            if (IncludeStart) DrawLeadIn(dc, samples, grid);
            DrawTrace(dc, samples);
            dc.Pop();
            DrawLabel(dc, high, grid.Right, grid.Top);
            DrawLabel(dc, high / 2, grid.Right, grid.Top + grid.Height / 2);
        }
        DrawLabel(dc, 0, grid.Right, grid.Bottom);
        dc.Pop();
    }

    private void DrawLeadIn(DrawingContext dc, Point?[] samples, Rect grid)
    {
        int firstIndex = Array.FindIndex(samples, point => point.HasValue);
        Point first = samples[firstIndex].Value;
        double x = firstIndex == 0 ? Math.Max(grid.Left, first.X - grid.Width / (Attempts - 1)) : first.X;
        var origin = new Point(x, grid.Bottom);
        dc.DrawLine(palette.LeadIn, origin, first);
        dc.DrawEllipse(null, palette.Axis, origin, 2.5, 2.5);
    }

    private void DrawGraticule(DrawingContext dc, Rect grid)
    {
        double centerX = grid.Left + grid.Width / 2, centerY = grid.Top + grid.Height / 2;
        for (int i = 0; i <= HorizontalDivisions; i++)
        {
            double x = grid.Left + grid.Width * i / HorizontalDivisions;
            dc.DrawLine(i == HorizontalDivisions / 2 ? palette.Axis : palette.Grid,
                new Point(x, grid.Top), new Point(x, grid.Bottom));
        }
        for (int i = 0; i <= VerticalDivisions; i++)
        {
            double y = grid.Top + grid.Height * i / VerticalDivisions;
            dc.DrawLine(i == VerticalDivisions / 2 ? palette.Axis : palette.Grid,
                new Point(grid.Left, y), new Point(grid.Right, y));
        }
        for (int i = 1; i < HorizontalDivisions * Subdivisions; i++)
        {
            double x = grid.Left + grid.Width * i / (HorizontalDivisions * Subdivisions);
            double tick = i % Subdivisions == 0 ? 4 : 2;
            dc.DrawLine(palette.Axis, new Point(x, centerY - tick), new Point(x, centerY + tick));
        }
        for (int i = 1; i < VerticalDivisions * Subdivisions; i++)
        {
            double y = grid.Top + grid.Height * i / (VerticalDivisions * Subdivisions);
            double tick = i % Subdivisions == 0 ? 4 : 2;
            dc.DrawLine(palette.Axis, new Point(centerX - tick, y), new Point(centerX + tick, y));
        }
        dc.DrawRectangle(null, palette.Axis, grid);
    }

    private void DrawTrace(DrawingContext dc, Point?[] samples)
    {
        var sweep = new StreamGeometry();
        using (var figure = sweep.Open())
        {
            bool connected = false;
            foreach (var point in samples)
            {
                if (!point.HasValue) { connected = false; continue; }
                if (connected) figure.LineTo(point.Value, true, true);
                else figure.BeginFigure(point.Value, false, false);
                connected = true;
            }
        }
        sweep.Freeze();
        dc.DrawGeometry(null, palette.OuterGlow, sweep);
        dc.DrawGeometry(null, palette.InnerGlow, sweep);
        dc.DrawGeometry(null, palette.Trace, sweep);

        for (int i = 0; i < samples.Length; i++)
        {
            if (!samples[i].HasValue) continue;
            Point point = samples[i].Value;
            if (i == samples.Length - 1) dc.DrawEllipse(palette.Halo, null, point, 4.1, 4.1);
            double radius = i == samples.Length - 1 ? 2.45 : 1.55;
            dc.DrawEllipse(palette.Marker, null, point, radius, radius);
        }
    }

    private void DrawLabel(DrawingContext dc, double value, double x, double y)
    {
        var text = new FormattedText(value.ToString("0.#", CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture, FlowDirection.LeftToRight, ScaleFont, 11, palette.Ink,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawLine(palette.Axis, new Point(x, y), new Point(x + 4, y));
        dc.DrawText(text, new Point(x + 7, y - text.Height / 2));
    }

    private static Color WithAlpha(Color color, byte alpha) { return Color.FromArgb(alpha, color.R, color.G, color.B); }

    private static SolidColorBrush FixedBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FixedPen(Color color, double weight)
    {
        var pen = new Pen(FixedBrush(color), weight) {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }
}
