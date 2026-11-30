using System.Text;
using PodBridge.App.Platform;
using PodBridge.App.Ui;
using PodBridge.Core.Battery;
using PodBridge.Core.Ble;

namespace PodBridge.App;

/// <summary>
/// Battery history, time left and the 24-hour chart. The history is fed from the same readings as
/// <see cref="BatteryMemory"/>, saved at most once a minute (and on exit), and turned into the
/// "About 2 h 10 min left" line (tray panel and Settings) and the chart (Settings).
/// </summary>
internal sealed partial class AppController
{
    private static readonly TimeSpan HistorySaveEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan OutlookRefresh = TimeSpan.FromSeconds(15);

    private readonly BatteryHistory _history = BatteryHistoryStore.Load();
    private DateTimeOffset _historySavedAt = DateTimeOffset.Now;
    private BatteryOutlook _outlook = BatteryOutlook.None;
    private (int Version, DateTimeOffset At) _outlookKey;
    private (int Version, long Slot, SettingsWindow Window)? _chartKey;

    /// <param name="exact">1 % readings from the advanced session. While those flow, the advert's
    /// 10 % steps are left out so the history doesn't zigzag between the two.</param>
    private void RecordBatteryHistory(AirPodsStatus s, bool exact = false)
    {
        if (!exact && _aap?.Battery is not null) return;
        _history.Observe(s);
    }

    private void SaveBatteryHistoryIfDue(DateTimeOffset now)
    {
        if (_history.Dirty && now - _historySavedAt >= HistorySaveEvery) SaveBatteryHistory();
    }

    private void SaveBatteryHistory()
    {
        if (!_history.Dirty) return;
        _historySavedAt = DateTimeOffset.Now;
        BatteryHistoryStore.Save(_history);
    }

    private BatteryOutlook CurrentOutlook(DateTimeOffset now)
    {
        if (_outlookKey.Version != _history.Version || now - _outlookKey.At >= OutlookRefresh || now < _outlookKey.At)
        {
            _outlook = BatteryEstimator.Estimate(_history, now);
            _outlookKey = (_history.Version, now);
        }
        return _outlook;
    }

    /// <summary>Pushes time left (and, with Settings open, the chart) to the windows. Cheap: cached.</summary>
    private void ApplyBatteryInsights(DateTimeOffset now)
    {
        if (_panel is null && _settings is null) return;
        var outlook = CurrentOutlook(now);
        _panel?.ApplyTimeLeft(outlook.Text);
        if (_settings is null) { _chartKey = null; return; }

        // The bars change only when a reading is added or a new half hour starts (or a new window opens).
        var key = (_history.Version, now.Ticks / BatteryChart.DefaultSlot.Ticks, _settings);
        ChartData? pods = null, @case = null;
        if (_chartKey != key)
        {
            _chartKey = key;
            pods = BatteryChart.Build(_history, ChartSeries.AirPods, now);
            @case = BatteryChart.Build(_history, ChartSeries.Case, now);
        }
        string? note = outlook.Learning
            ? "PodBridge is learning how long your AirPods last. Time left appears after an hour or two of listening."
            : null;
        _settings.ApplyBatteryInsights(new BatteryInsightsState(outlook.Text, note, pods, @case));
    }

    private void AppendBatteryDiagnostics(StringBuilder sb)
    {
        var now = DateTimeOffset.Now;
        var o = BatteryEstimator.Estimate(_history, now);
        static string Rate(RateEstimate? r) => r is null ? "none" :
            $"{r.MinutesPer10:0.0} min/10% ({r.Intervals} steps, {r.MeasuredPoints:0} pts{(r.Reliable ? "" : ", not enough yet")})";
        var first = _history.Samples.Count > 0 ? _history.Samples[0].At.ToLocalTime().ToString("d MMM HH:mm") : "–";
        sb.AppendLine().AppendLine(
            $"Battery history: {_history.Samples.Count} readings since {first}; drain L {Rate(o.LeftDrain)}, " +
            $"R {Rate(o.RightDrain)}; charge {Rate(o.Charge)}; now: {o.Text ?? (o.Learning ? "learning" : "–")}");
    }
}
