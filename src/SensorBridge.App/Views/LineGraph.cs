using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using SensorBridge.Core.Hardware;

namespace SensorBridge.App.Views;

/// <summary>
/// A sensor's recent values as a line with a soft fill. As a sparkline it is just the line; with
/// <see cref="ShowAxes"/> it adds grid lines, value labels and a time scale.
/// </summary>
public sealed class LineGraph : Control
{
    public static readonly StyledProperty<SensorHistory?> HistoryProperty = AvaloniaProperty.Register<LineGraph, SensorHistory?>(nameof(History));
    public static readonly StyledProperty<int> RevisionProperty = AvaloniaProperty.Register<LineGraph, int>(nameof(Revision));
    public static readonly StyledProperty<TimeSpan> WindowProperty = AvaloniaProperty.Register<LineGraph, TimeSpan>(nameof(Window), TimeSpan.FromMinutes(2));
    public static readonly StyledProperty<IBrush?> StrokeProperty = AvaloniaProperty.Register<LineGraph, IBrush?>(nameof(Stroke), Brushes.DodgerBlue);
    public static readonly StyledProperty<bool> ShowAxesProperty = AvaloniaProperty.Register<LineGraph, bool>(nameof(ShowAxes));
    public static readonly StyledProperty<string> UnitProperty = AvaloniaProperty.Register<LineGraph, string>(nameof(Unit), "");
    /// <summary>Percentages are drawn on a fixed 0–100 scale.</summary>
    public static readonly StyledProperty<double> FixedMaxProperty = AvaloniaProperty.Register<LineGraph, double>(nameof(FixedMax), double.NaN);

    static LineGraph() => AffectsRender<LineGraph>(HistoryProperty, RevisionProperty, WindowProperty, StrokeProperty, ShowAxesProperty, FixedMaxProperty);

    public SensorHistory? History { get => GetValue(HistoryProperty); set => SetValue(HistoryProperty, value); }
    public int Revision { get => GetValue(RevisionProperty); set => SetValue(RevisionProperty, value); }
    public TimeSpan Window { get => GetValue(WindowProperty); set => SetValue(WindowProperty, value); }
    public IBrush? Stroke { get => GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public bool ShowAxes { get => GetValue(ShowAxesProperty); set => SetValue(ShowAxesProperty, value); }
    public string Unit { get => GetValue(UnitProperty); set => SetValue(UnitProperty, value); }
    public double FixedMax { get => GetValue(FixedMaxProperty); set => SetValue(FixedMaxProperty, value); }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        if (History is not { } history || bounds.Width < 10 || bounds.Height < 10) return;
        var now = DateTime.Now;
        var samples = history.Since(now - Window);
        var values = samples.Where(s => s.Value is not null).Select(s => s.Value!.Value).ToList();
        // Until there's a whole window of data, the graph stretches over what there is.
        var span = samples.Count > 0 ? now - samples[0].Time : Window;
        if (span < Window) span = span < TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : span;
        else span = Window;
        var from = now - span;

        var text = this.TryFindResource("MutedTextBrush", ActualThemeVariant, out var found) && found is IBrush muted ? muted : Brushes.Gray;
        const double labelWidth = 44, labelHeight = 18;
        var plot = ShowAxes
            ? new Rect(0, 6, Math.Max(1, bounds.Width - labelWidth), Math.Max(1, bounds.Height - labelHeight - 6))
            : new Rect(0, 2, bounds.Width, bounds.Height - 4);

        var (lo, hi) = Range(values);
        double X(DateTime t) => plot.Left + plot.Width * Math.Clamp((t - from).TotalMilliseconds / span.TotalMilliseconds, 0, 1);
        double Y(double v) => plot.Bottom - plot.Height * Math.Clamp((v - lo) / (hi - lo), 0, 1);

        if (ShowAxes)
        {
            var grid = new Pen(new SolidColorBrush(Colors.Gray, 0.18), 1);
            for (var i = 0; i <= 3; i++)
            {
                var v = lo + (hi - lo) * i / 3;
                var y = Math.Round(Y(v)) + 0.5;
                context.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
                DrawText(context, $"{Format(v)} {Unit}".TrimEnd(), new Point(plot.Right + 6, y - 7), text);
            }
            DrawText(context, span.TotalMinutes >= 1 ? $"-{span.TotalMinutes:0}m" : $"-{span.TotalSeconds:0}s", new Point(plot.Left, plot.Bottom + 3), text);
            DrawText(context, "now", new Point(plot.Right - 22, plot.Bottom + 3), text);
        }
        if (values.Count == 0) return;

        // Missing readings break the line into runs.
        var runs = new List<List<Point>>();
        List<Point>? run = null;
        foreach (var s in samples)
        {
            if (s.Value is not { } v) { run = null; continue; }
            if (run is null) runs.Add(run = []);
            run.Add(new Point(X(s.Time), Y(v)));
        }

        var stroke = Stroke ?? Brushes.DodgerBlue;
        var color = stroke is ISolidColorBrush solid ? solid.Color : Colors.DodgerBlue;
        var fill = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.FromArgb(90, color.R, color.G, color.B), 0), new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1) },
        };
        var pen = new Pen(stroke, ShowAxes ? 2 : 1.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        foreach (var points in runs)
        {
            if (points.Count == 1)
            {
                context.DrawEllipse(stroke, null, points[0], 1.6, 1.6);
                continue;
            }
            var area = new StreamGeometry();
            using (var g = area.Open())
            {
                g.BeginFigure(new Point(points[0].X, plot.Bottom), true);
                foreach (var p in points) g.LineTo(p);
                g.LineTo(new Point(points[^1].X, plot.Bottom));
                g.EndFigure(true);
            }
            context.DrawGeometry(fill, null, area);

            var line = new StreamGeometry();
            using (var g = line.Open())
            {
                g.BeginFigure(points[0], false);
                foreach (var p in points.Skip(1)) g.LineTo(p);
                g.EndFigure(false);
            }
            context.DrawGeometry(null, pen, line);
        }
        if (ShowAxes) context.DrawEllipse(stroke, null, runs[^1][^1], 3, 3);
    }

    /// <summary>The value range shown: 0–100 for percentages, otherwise the data with some room, never flatter than 2 units.</summary>
    private (double Lo, double Hi) Range(List<double> values)
    {
        if (!double.IsNaN(FixedMax)) return (0, Math.Max(FixedMax, values.Count > 0 ? values.Max() : 0));
        if (values.Count == 0) return (0, 1);
        double min = values.Min(), max = values.Max();
        var pad = Math.Max((max - min) * 0.15, 1);
        var lo = Math.Max(min >= 0 ? 0 : double.MinValue, min - pad);
        return (Math.Floor(lo), Math.Ceiling(max + pad));
    }

    private static string Format(double v) => Math.Abs(v) >= 100 ? $"{v:0}" : $"{v:0.#}";

    private static void DrawText(DrawingContext context, string s, Point at, IBrush brush)
    {
        var formatted = new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 11, brush) { };
        context.DrawText(formatted, at);
    }
}
