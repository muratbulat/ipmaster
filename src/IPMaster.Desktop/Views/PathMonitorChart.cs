using System.Globalization;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;

namespace IPMaster.Desktop.Views;

/// <summary>
/// Latency over time with a loss band (D-140): a line of round trips, a band under it marking rounds without a reply (critical
/// colour) and rounds not sent (grid colour), route changes as dashed verticals. Mouse wheel zooms around the pointer,
/// dragging pans, double-click shows the whole range again; the value under the pointer is reported through <see cref="Hovered"/>.
/// Theme colours only (IpmSeries1, IpmChartCritical, IpmChartGrid).
/// </summary>
internal sealed class PathMonitorChart : Styling.ThemedControl
{
    /// <summary>One value per round or minute: milliseconds, NaN = no reply (or loss in the minute), negative = not sent.</summary>
    public IReadOnlyList<(DateTimeOffset At, float Ms)> Points { get; set; } = [];

    /// <summary>Route changes drawn as verticals.</summary>
    public IReadOnlyList<DateTimeOffset> Marks { get; set; } = [];

    /// <summary>The range shown when not zoomed: the last <see cref="Span"/> before the newest point (null = everything).</summary>
    public TimeSpan? Span { get; set; } = TimeSpan.FromMinutes(15);

    public event Action<string>? Hovered;

    private (DateTimeOffset From, DateTimeOffset To)? _zoom;
    private Point? _drag;
    private const double Left = 56, Bottom = 22, Top = 8, Right = 8, Band = 10;

    public void ResetZoom()
    {
        _zoom = null;
        InvalidateVisual();
    }

    private (DateTimeOffset From, DateTimeOffset To) Range()
    {
        if (_zoom is { } z) return z;
        if (Points.Count == 0) return (DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow);
        var to = Points[^1].At;
        var from = Span is { } s ? to - s : Points[0].At;
        if (to - from < TimeSpan.FromSeconds(10)) from = to - TimeSpan.FromSeconds(10);
        return (from, to);
    }

    private Rect Plot => new(Left, Top, Math.Max(1, Bounds.Width - Left - Right), Math.Max(1, Bounds.Height - Top - Bottom - Band - 4));

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width < 80 || Bounds.Height < 60) return;
        var plot = Plot;
        var band = new Rect(plot.Left, plot.Bottom + 4, plot.Width, Band);
        var text = Brush(Styling.Theme.Keys.ChartText);
        context.FillRectangle(Brush(Styling.Theme.Keys.ChartSurface), plot);
        context.FillRectangle(Brush(Styling.Theme.Keys.ChartSurface), band);
        var (from, to) = Range();
        var seconds = Math.Max(1, (to - from).TotalSeconds);
        var visible = Points.Where(p => p.At >= from && p.At <= to).ToList();
        var max = Math.Max(1, visible.Where(p => p.Ms >= 0).Select(p => (double)p.Ms).DefaultIfEmpty(1).Max() * 1.15);
        double X(DateTimeOffset t) => plot.Left + (t - from).TotalSeconds / seconds * plot.Width;
        double Y(double v) => plot.Bottom - Math.Min(v, max) / max * plot.Height;
        FormattedText Label(string s) => new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, Styling.Theme.TypeScale.Caption, text);

        var grid = Pen(Styling.Theme.Keys.ChartGrid, 1);
        for (var i = 0; i <= 4; i++)
        {
            var v = max * i / 4;
            context.DrawLine(grid, new Point(plot.Left, Y(v)), new Point(plot.Right, Y(v)));
            context.DrawText(Label(v < 10 ? $"{v:0.#} ms" : $"{v:0} ms"), new Point(4, Y(v) - 8));
        }

        context.DrawText(Label(from.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture)), new Point(plot.Left, band.Bottom + 2));
        var end = Label(to.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture));
        context.DrawText(end, new Point(plot.Right - end.Width, band.Bottom + 2));
        var markPen = new Pen(Brush(Styling.Theme.Keys.Series3), 1, DashStyle.Dash);
        foreach (var m in Marks.Where(m => m >= from && m <= to)) context.DrawLine(markPen, new Point(X(m), plot.Top), new Point(X(m), plot.Bottom));

        var line = Pen(Styling.Theme.Keys.Series1, 1.5);
        var lost = Brush(Styling.Theme.Keys.ChartCritical);
        var notSent = Brush(Styling.Theme.Keys.ChartGrid);
        var tick = Math.Max(1.5, plot.Width / Math.Max(1, visible.Count) * 0.8);
        Point? prev = null;
        foreach (var p in visible)
        {
            var x = X(p.At);
            if (float.IsNaN(p.Ms) || p.Ms < 0)
            {
                context.FillRectangle(float.IsNaN(p.Ms) ? lost : notSent, new Rect(x - tick / 2, band.Top, tick, band.Height));
                prev = null;
                continue;
            }

            var pt = new Point(x, Y(p.Ms));
            if (prev is { } q) context.DrawLine(line, q, pt);
            else context.DrawEllipse(Brush(Styling.Theme.Keys.Series1), null, pt, 1.5, 1.5);
            prev = pt;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var (from, to) = Range();
        var plot = Plot;
        var ratio = Math.Clamp((e.GetPosition(this).X - plot.Left) / plot.Width, 0, 1);
        var span = (to - from).TotalSeconds * (e.Delta.Y > 0 ? 0.8 : 1.25);
        span = Math.Clamp(span, 10, 366 * 86400);
        var center = from + TimeSpan.FromSeconds((to - from).TotalSeconds * ratio);
        _zoom = (center - TimeSpan.FromSeconds(span * ratio), center + TimeSpan.FromSeconds(span * (1 - ratio)));
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.ClickCount == 2)
        {
            ResetZoom();
            return;
        }

        _drag = e.GetPosition(this);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _drag = null;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        var (from, to) = Range();
        var plot = Plot;
        var at = from + TimeSpan.FromSeconds((to - from).TotalSeconds * Math.Clamp((pos.X - plot.Left) / plot.Width, 0, 1));
        if (_drag is { } d)
        {
            var shift = TimeSpan.FromSeconds((d.X - pos.X) / plot.Width * (to - from).TotalSeconds);
            _zoom = (from + shift, to + shift);
            _drag = pos;
            InvalidateVisual();
            return;
        }

        if (Points.Count == 0) return;
        var near = Points.MinBy(p => Math.Abs((p.At - at).TotalSeconds));
        var value = float.IsNaN(near.Ms) ? "no reply" : near.Ms < 0 ? "not sent" : $"{near.Ms.ToString("0.#", CultureInfo.CurrentCulture)} ms";
        Hovered?.Invoke($"{near.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture)}: {value}");
    }
}
