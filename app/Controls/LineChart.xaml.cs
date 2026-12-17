using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace LinpackOC.Controls;

/// <summary>Single-series time chart with a crosshair tooltip.</summary>
public sealed partial class LineChart : UserControl
{
    const double PadLeft = 40, PadRight = 10, PadTop = 8, PadBottom = 20;

    readonly List<Point> points = [];
    double markX = double.NaN, x1 = 1, y0, y1 = 1;

    public LineChart()
    {
        InitializeComponent();
        Plot.SizeChanged += (_, _) => Redraw();
        ActualThemeChanged += (_, _) => Redraw();
        Plot.PointerMoved += OnPointerMoved;
        Plot.PointerExited += (_, _) => HideTip();
    }

    public string Title { get => TitleText.Text; set => TitleText.Text = value; }
    public string Headline { get => HeadlineText.Text; set => HeadlineText.Text = value; }
    public string Note { get => NoteText.Text; set => NoteText.Text = value; }
    public string ValueFormat { get; set; } = "0";
    public string Unit { get; set; } = "";
    public bool ZeroBased { get; set; } = true;
    /// <summary>Y range before there is any data.</summary>
    public double EmptyMin { get; set; }
    public double EmptyMax { get; set; } = 100;

    public IReadOnlyList<Point> Points => points;

    /// <summary>X at the left edge; 0 for elapsed time, 1 for run numbers.</summary>
    public double XMin { get; set; }
    public string OriginLabel { get; set; } = "0";
    public Func<double, string> XLabel { get; set; } = x => $"{x:0.0} s";

    public void Reset()
    {
        points.Clear();
        markX = double.NaN;
        Headline = "--";
        Note = "";
        HideTip();
        Redraw();
    }

    public void Add(double x, double y)
    {
        points.Add(new Point(x, y));
        Redraw();
    }

    /// <summary>Vertical line where a new phase starts.</summary>
    public void SetMark(double x, string label)
    {
        markX = x;
        MarkText.Text = label;
        Redraw();
    }

    double X(double x) => PadLeft + (x - XMin) / (x1 - XMin) * (Plot.ActualWidth - PadLeft - PadRight);
    double Y(double y) => PadTop + (y1 - y) / (y1 - y0) * (Plot.ActualHeight - PadTop - PadBottom);

    void Redraw()
    {
        double w = Plot.ActualWidth, h = Plot.ActualHeight;
        if (w < PadLeft + PadRight + 20 || h < PadTop + PadBottom + 20) return;

        double lo = points.Count > 0 ? points.Min(p => p.Y) : EmptyMin, hi = points.Count > 0 ? points.Max(p => p.Y) : EmptyMax;
        double step;
        (y0, y1, step) = NiceScale(ZeroBased ? 0 : lo, hi);
        x1 = points.Count > 0 ? Math.Max(points[^1].X, XMin + 1) : XMin + 1;

        Back.Children.Clear();
        for (double v = y0; v <= y1 + step / 2; v += step)
        {
            double y = Y(v);
            Back.Children.Add(new Line { X1 = PadLeft, X2 = w - PadRight, Y1 = y, Y2 = y, Stroke = GridProto.Stroke, StrokeThickness = 1 });
            AddTick(v.ToString(step < 0.01 ? "0.000" : step < 0.1 ? "0.00" : step < 1 ? "0.0" : "#,0"), 0, y - 8, PadLeft - 8, TextAlignment.Right);
        }
        if (points.Count > 0)
        {
            AddTick(OriginLabel, PadLeft, h - PadBottom + 4, 60, TextAlignment.Left);
            AddTick(XLabel(x1), w - PadRight - 60, h - PadBottom + 4, 60, TextAlignment.Right);
        }

        bool mark = !double.IsNaN(markX) && points.Count > 0 && markX <= x1;
        Mark.Visibility = MarkText.Visibility = mark ? Visibility.Visible : Visibility.Collapsed;
        if (mark)
        {
            Mark.X1 = Mark.X2 = X(markX);
            Mark.Y1 = PadTop;
            Mark.Y2 = h - PadBottom;
            MarkText.Measure(new Size(200, 40));
            double mw = MarkText.DesiredSize.Width, min = PadLeft + 14, max = Math.Max(min, w - PadRight - 50 - mw);
            Canvas.SetLeft(MarkText, Math.Clamp(X(markX) - mw / 2, min, max));
            Canvas.SetTop(MarkText, h - PadBottom + 4);
        }

        bool any = points.Count > 1;
        Stroke.Data = any ? Geometry(false) : null;
        Area.Data = any ? Geometry(true) : null;
        End.Visibility = points.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (points.Count > 0) MoveDot(points[^1]);
    }

    void AddTick(string text, double x, double y, double width, TextAlignment align)
    {
        var t = new TextBlock { Text = text, FontSize = 11, Width = width, TextAlignment = align, Foreground = TickProto.Foreground };
        Canvas.SetLeft(t, x);
        Canvas.SetTop(t, y);
        Back.Children.Add(t);
    }

    void MoveDot(Point p)
    {
        Canvas.SetLeft(End, X(p.X) - 6);
        Canvas.SetTop(End, Y(p.Y) - 6);
    }

    PathGeometry Geometry(bool area)
    {
        var line = new PolyLineSegment();
        foreach (var p in points) line.Points.Add(new Point(X(p.X), Y(p.Y)));
        var figure = new PathFigure { StartPoint = line.Points[0], IsFilled = area, IsClosed = area };
        if (area)
        {
            line.Points.Add(new Point(X(points[^1].X), Y(y0)));
            line.Points.Add(new Point(X(points[0].X), Y(y0)));
        }
        figure.Segments.Add(line);
        var g = new PathGeometry();
        g.Figures.Add(figure);
        return g;
    }

    void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (points.Count == 0) return;
        double px = e.GetCurrentPoint(Plot).Position.X;
        var p = points.MinBy(q => Math.Abs(X(q.X) - px));
        MoveDot(p);
        Cross.X1 = Cross.X2 = X(p.X);
        Cross.Y1 = PadTop;
        Cross.Y2 = Plot.ActualHeight - PadBottom;
        TipText.Text = $"{XLabel(p.X)}   {p.Y.ToString(ValueFormat)} {Unit}";
        Cross.Visibility = Tip.Visibility = Visibility.Visible;
        Tip.Measure(new Size(300, 100));
        double tw = Tip.DesiredSize.Width, x = X(p.X) + 10;
        Canvas.SetLeft(Tip, x + tw > Plot.ActualWidth ? X(p.X) - tw - 10 : x);
        Canvas.SetTop(Tip, PadTop);
    }

    void HideTip()
    {
        Cross.Visibility = Tip.Visibility = Visibility.Collapsed;
        if (points.Count > 0) MoveDot(points[^1]);
    }

    /// <summary>Rounded axis range with two to four intervals.</summary>
    public static (double Lo, double Hi, double Step) NiceScale(double lo, double hi)
    {
        if (hi - lo < 1e-9) hi = lo + Math.Max(Math.Abs(lo) * 0.02, 0.1);
        double raw = (hi - lo) / 2.5, mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double step = mag * ((raw / mag) switch { <= 1 => 1, <= 2 => 2, <= 2.5 => 2.5, <= 5 => 5, _ => 10 });
        return (Math.Floor(lo / step + 1e-9) * step, Math.Ceiling(hi / step - 1e-9) * step, step);
    }
}
