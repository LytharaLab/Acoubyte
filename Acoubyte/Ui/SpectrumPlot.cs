using System.Globalization;
using Acoubyte.Audio;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Acoubyte.Ui;

public sealed class SpectrumPlot : Control
{
    private const float Floor = -78;
    private const float Ceiling = -6;
    private static readonly IBrush Background = new SolidColorBrush(Color.Parse("#0B141F"));
    private static readonly IBrush Text = new SolidColorBrush(Color.Parse("#91A7BA"));
    private static readonly IPen Grid = new Pen(new SolidColorBrush(Color.Parse("#283A4B")), 1);
    private static readonly IPen BandEdge = new Pen(new SolidColorBrush(Color.Parse("#476175")), 1, DashStyle.Dash);
    private static readonly Typeface Mono = new(new FontFamily("Cascadia Mono, Consolas"));
    private readonly float[] bins = new float[SpectrumMeter.WindowSize / 2];
    private readonly float[] smoothed = Enumerable.Repeat(Floor, SpectrumMeter.WindowSize / 2).ToArray();

    public Color Accent { get; set; } = Color.Parse("#67E4C4");

    public double Update(SpectrumMeter? meter)
    {
        double level = -90;
        if (meter is null)
            Array.Fill(bins, Floor);
        else
            level = meter.Read(bins);

        bool changed = false;
        for (int i = 0; i < bins.Length; i++)
        {
            float sample = Math.Max(Floor, bins[i]);
            float next = Math.Max(sample, 0.74f * smoothed[i] + 0.26f * sample);
            changed |= Math.Abs(next - smoothed[i]) > 0.025f;
            smoothed[i] = next;
        }

        if (changed)
            InvalidateVisual();
        return level;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width < 110 || bounds.Height < 44)
            return;

        context.FillRectangle(Background, bounds, 9);
        const double left = 34;
        const double top = 12;
        const double right = 14;
        double width = bounds.Width - left - right;
        double height = bounds.Height - top - 24;
        double X(double hz) => left + hz / 6000 * width;
        double Y(double db) => top + (Ceiling - Math.Clamp(db, Floor, Ceiling)) / (Ceiling - Floor) * height;

        context.FillRectangle(new SolidColorBrush(Color.FromArgb(13, Accent.R, Accent.G, Accent.B)),
            new Rect(X(300), top, X(3400) - X(300), height));
        for (int hz = 0; hz <= 6000; hz += 1000)
        {
            double x = X(hz);
            context.DrawLine(Grid, new Point(x, top), new Point(x, top + height));
            string label = hz == 0 ? "0" : $"{hz / 1000}k";
            Label(context, label, Math.Min(bounds.Width - 16, x - (hz == 0 ? 2 : 5)), top + height + 6);
        }

        for (int db = -12; db >= -72; db -= 20)
        {
            double y = Y(db);
            context.DrawLine(Grid, new Point(left, y), new Point(left + width, y));
            Label(context, db.ToString(CultureInfo.InvariantCulture), 6, y - 6);
        }

        context.DrawLine(BandEdge, new Point(X(300), top), new Point(X(300), top + height));
        context.DrawLine(BandEdge, new Point(X(3400), top), new Point(X(3400), top + height));

        var area = new StreamGeometry();
        var trace = new StreamGeometry();
        using (StreamGeometryContext fill = area.Open())
        using (StreamGeometryContext line = trace.Open())
        {
            int points = Math.Min(300, (int)width);
            fill.BeginFigure(new Point(left, top + height), true);
            for (int i = 0; i <= points; i++)
            {
                int lo = i * bins.Length / (points + 1);
                int hi = Math.Max(lo + 1, (i + 1) * bins.Length / (points + 1));
                float value = Floor;
                for (int bin = lo; bin < hi; bin++)
                    value = Math.Max(value, smoothed[bin]);
                var point = new Point(left + (double)i / points * width, Y(value));
                fill.LineTo(point);
                if (i == 0)
                    line.BeginFigure(point, false);
                else
                    line.LineTo(point);
            }

            fill.LineTo(new Point(left + width, top + height));
            fill.EndFigure(true);
            line.EndFigure(false);
        }

        var gradient = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new(Color.FromArgb(129, Accent.R, Accent.G, Accent.B), 0),
                new(Color.FromArgb(13, Accent.R, Accent.G, Accent.B), 1),
            },
        };
        context.DrawGeometry(gradient, null, area);
        context.DrawGeometry(null, new Pen(new SolidColorBrush(Accent), 1.4), trace);
    }

    private static void Label(DrawingContext context, string value, double x, double y)
    {
        var label = new FormattedText(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Mono, 10, Text);
        context.DrawText(label, new Point(x, y));
    }
}
