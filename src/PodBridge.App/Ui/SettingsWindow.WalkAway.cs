using System.Windows.Controls;
using PodBridge.Core.Features;

namespace PodBridge.App.Ui;

/// <summary>The "Security" block: walk-away lock on/off and its delay. Self-contained so the block
/// can move when Settings is reorganised.</summary>
public partial class SettingsWindow
{
    private void InitWalkAway()
    {
        int[] choices = WalkAwayLock.DelayChoices;
        foreach (int s in choices)
            WalkAwayDelayCombo.Items.Add(new ComboBoxItem
            {
                Content = s < 60 ? $"{s} seconds" : s == 60 ? "1 minute" : $"{s / 60} minutes",
            });

        _loading = true;
        WalkAwaySw.IsChecked = _cfg.WalkAwayLock;
        // A hand-edited value that isn't offered shows as the nearest choice (and is kept until changed).
        int current = (int)WalkAwayLock.DelayFor(_cfg).TotalSeconds;
        WalkAwayDelayCombo.SelectedIndex = Array.IndexOf(choices, choices.MinBy(c => Math.Abs(c - current)));
        WalkAwayDelayCombo.IsEnabled = _cfg.WalkAwayLock;
        _loading = false;

        Bind(WalkAwaySw, v => { _cfg.WalkAwayLock = v; WalkAwayDelayCombo.IsEnabled = v; });
        WalkAwayDelayCombo.SelectionChanged += (_, _) =>
            Change(() => _cfg.WalkAwayLockSeconds = choices[Math.Max(0, WalkAwayDelayCombo.SelectedIndex)]);
    }
}
