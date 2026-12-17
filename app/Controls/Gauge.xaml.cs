using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace LinpackOC.Controls;

public sealed partial class Gauge : UserControl
{
    const double Cx = 130, Cy = 130, R = 114, Start = 140, Sweep = 260;   // degrees, clockwise from 3 o'clock

    public static readonly DependencyProperty ShownProperty =
        DependencyProperty.Register("Shown", typeof(double), typeof(Gauge), new PropertyMetadata(0.0, (d, _) => ((Gauge)d).Draw()));

    double max = 1200, best;
    bool blank = true;

    public Gauge()
    {
        InitializeComponent();
        Track.Data = ArcPath(0, 1);
        Draw();
    }

    public void SetScale(double bestGflops)
    {
        best = bestGflops;
        max = best > 0 ? NiceCeil(best * 1.15) : 100;   // without a best yet, the scale grows during the run
        Draw();
    }

    public void Clear()
    {
        blank = true;
        Animate(0, 200);
    }

    public void Set(double gflops, int milliseconds = 350)
    {
        blank = false;
        if (gflops > max * 0.95) max = NiceCeil(gflops * 1.25);
        Animate(gflops, milliseconds);
    }

    void Animate(double to, int ms)
    {
        var a = new DoubleAnimation
        {
            To = to, Duration = TimeSpan.FromMilliseconds(ms), EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(a, this);
        Storyboard.SetTargetProperty(a, "Shown");
        var s = new Storyboard();
        s.Children.Add(a);
        s.Begin();
    }

    static double NiceCeil(double v)
    {
        double step = v < 200 ? 50 : v < 1000 ? 100 : v < 5000 ? 500 : 1000;
        return Math.Max(100, Math.Ceiling(v / step) * step);
    }

    public double Shown { get => (double)GetValue(ShownProperty); set => SetValue(ShownProperty, value); }

    void Draw()
    {
        double f = Math.Clamp(Shown / max, 0, 1);
        Arc.Data = f > 0.004 ? ArcPath(0, f) : null;
        Number.Text = blank ? "--" : Shown.ToString("0");
        MaxText.Text = max.ToString("#,0");
        BestText.Text = best > 0 ? $"Persönlicher Bestwert {best:0.0}" : "";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, blank ? "Rechenleistung – nicht gemessen" : $"Rechenleistung {Shown:0} GFLOPS");
        BestTick.Data = best > 0 ? new LineGeometry { StartPoint = At(best / max, R - 14), EndPoint = At(best / max, R + 14) } : null;
    }

    static Point At(double f, double r)
    {
        double a = (Start + Sweep * f) * Math.PI / 180;
        return new Point(Cx + r * Math.Cos(a), Cy + r * Math.Sin(a));
    }

    static PathGeometry ArcPath(double from, double to)
    {
        var fig = new PathFigure { StartPoint = At(from, R) };
        fig.Segments.Add(new ArcSegment
        {
            Point = At(to, R), Size = new Size(R, R), SweepDirection = SweepDirection.Clockwise, IsLargeArc = (to - from) * Sweep > 180,
        });
        var g = new PathGeometry();
        g.Figures.Add(fig);
        return g;
    }
}
