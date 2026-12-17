using LinpackOC.Services;
using Microsoft.UI.Xaml.Controls;

namespace LinpackOC.Controls;

public sealed partial class CheckTile : UserControl
{
    string hint = "";

    public CheckTile()
    {
        InitializeComponent();
        Dot.Fill = Theme.Brush(State.Idle);
        ValueText.Text = "Nicht ausgeführt";
    }

    public string Label { get => LabelText.Text; set => LabelText.Text = value; }

    /// <summary>What the check is about; shown until there is a result.</summary>
    public string Hint { get => hint; set => HintText.Text = hint = value; }

    public State State { get; private set; }

    public void Set(State state, string value, string? detail = null)
    {
        State = state;
        Dot.Fill = Theme.Brush(state);
        ValueText.Text = value;
        HintText.Text = detail ?? hint;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, $"{Label} {value} {HintText.Text}");
    }
}
