using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using PodBridge.Core.Battery;

namespace PodBridge.App.Ui;

/// <param name="TimeLeft">"About 2 h 10 min left" / "Charged in about 25 min", or null.</param>
/// <param name="Note">A quiet explanation under the chart (e.g. still learning), or null.</param>
/// <param name="Pods">New AirPods bars, or null to keep the current ones.</param>
/// <param name="Case">New case bars, or null to keep the current ones.</param>
public sealed record BatteryInsightsState(string? TimeLeft, string? Note, ChartData? Pods, ChartData? Case);

/// <summary>Time left and the 24-hour battery chart, with an AirPods / Case switch.</summary>
public partial class BatteryInsights : UserControl
{
    private ChartData? _pods, _case;

    public BatteryInsights()
    {
        InitializeComponent();
        PodsSeg.Checked += (_, _) => ShowSeries();
        CaseSeg.Checked += (_, _) => ShowSeries();
    }

    public void Apply(BatteryInsightsState s)
    {
        TimeLeftText.Text = s.TimeLeft ?? "";
        TimeLeftText.Visibility = s.TimeLeft is null ? Visibility.Collapsed : Visibility.Visible;
        NoteText.Text = s.Note ?? "";
        NoteText.Visibility = s.Note is null ? Visibility.Collapsed : Visibility.Visible;
        if (s.Pods is null && s.Case is null) return;
        _pods = s.Pods ?? _pods;
        _case = s.Case ?? _case;
        ShowSeries();
    }

    private void ShowSeries()
    {
        var data = CaseSeg.IsChecked == true ? _case : _pods;
        Chart.Data = data;
        // Screen readers get the chart as a sentence: levels every few hours, charging, latest.
        AutomationProperties.SetName(Chart, data is null
            ? "Battery over the last 24 hours: no readings yet."
            : BatteryChart.Describe(data, BatteryChartView.ClockTime));
    }
}
