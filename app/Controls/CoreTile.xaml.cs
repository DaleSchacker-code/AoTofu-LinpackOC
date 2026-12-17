using LinpackOC.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LinpackOC.Controls;

public sealed partial class CoreTile : UserControl
{
    public double PeakMhz { get; set; }

    public CoreTile(int index)
    {
        InitializeComponent();
        NameText.Text = $"Kern {index}";
        Set(State.Idle, "Wartet");
    }

    public void SetClock(double mhz) => ClockText.Text = (mhz / 1000).ToString("0.00");
    public void SetDetail(string text) => DetailText.Text = text;

    public void Reset()
    {
        PeakMhz = 0;
        ClockText.Text = "--";
        DetailText.Text = " ";
        Set(State.Idle, "Wartet");
    }

    public void Set(State state, string text)
    {
        StateText.Text = text;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, $"{NameText.Text} {text}");
        Dot.Fill = Theme.Brush(state);
        Busy.IsIndeterminate = state == State.Running;
        Busy.Opacity = state == State.Running ? 1 : 0;
        Frame.BorderBrush = state is State.Fail or State.Running ? Theme.Brush(state) : Theme.Get("CardStrokeColorDefaultBrush");
    }
}

public static class Theme
{
    public static Brush Get(string key) => (Brush)Application.Current.Resources[key];

    public static Brush Brush(State state) => Get(state switch
    {
        State.Pass => "SystemFillColorSuccessBrush",
        State.Warn => "SystemFillColorCautionBrush",
        State.Fail => "SystemFillColorCriticalBrush",
        State.Running => "AccentFillColorDefaultBrush",
        _ => "ControlStrongFillColorDefaultBrush",
    });
}
