using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PodBridge.Core.Features;

namespace PodBridge.App.Ui;

/// <summary>
/// Experimental "Find My AirPods": one warmer/colder meter per pod, for the one that rolled under
/// the desk. Readings come from <see cref="PodFinder"/> (smoothed Bluetooth signal per pod).
/// Screen readers hear each pod's state when it changes ("Left: close, getting warmer"), at most
/// every couple of seconds per pod, not on every refresh.
/// </summary>
public partial class FindPodsWindow : Window
{
    private readonly Func<DateTimeOffset, (PodReading Left, PodReading Right)> _read;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly PodView _left, _right;

    public FindPodsWindow(Func<DateTimeOffset, (PodReading Left, PodReading Right)> read, bool learned)
    {
#pragma warning disable WPF0001 // Fluent theme is still flagged experimental in .NET 10
        ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
        InitializeComponent();
        _read = read;
        _left = new PodView("Left", LeftState, LeftMeter, LeftDetail);
        _right = new PodView("Right", RightState, RightMeter, RightDetail);
        if (!learned)
            IntroText.Text = "Set up your AirPods first (Settings → Help → Set up different AirPods…), so PodBridge knows which ones are yours.";

        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { Refresh(); _timer.Start(); };
        Closed += (_, _) => _timer.Stop();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    private void Refresh()
    {
        var now = DateTimeOffset.Now;
        var (left, right) = _read(now);
        _left.Apply(left, now);
        _right.Apply(right, now);
    }

    private sealed class PodView(string name, TextBlock state, ProgressBar meter, TextBlock detail)
    {
        private static readonly TimeSpan AnnounceEvery = TimeSpan.FromSeconds(2);
        private string? _announced;
        private DateTimeOffset _announcedAt;
        private double _target = -1;

        public void Apply(PodReading r, DateTimeOffset now)
        {
            string stateText, detailText, spoken;
            if (!r.Heard)
            {
                stateText = "Not heard";
                detailText = r.SinceLast is { } since ? $"Last heard {Age(since)} ago." : "Waiting for a signal…";
                spoken = $"{name}: not heard";
            }
            else
            {
                stateText = r.Proximity switch
                {
                    Proximity.VeryClose => "Very close",
                    Proximity.Close => "Close",
                    Proximity.Nearby => "Nearby",
                    _ => "Far away",
                };
                string trend = r.Trend switch
                {
                    Warmth.Warmer => "Getting warmer",
                    Warmth.Colder => "Getting colder",
                    _ => "Steady",
                };
                detailText = $"{trend} · {r.Rssi:0} dBm".Replace('-', '−');
                spoken = $"{name}: {stateText.ToLowerInvariant()}, {trend.ToLowerInvariant()}";
            }

            state.Text = stateText;
            state.SetResourceReference(TextBlock.ForegroundProperty, r.Heard ? "LabelBrush" : "SecondaryLabelBrush");
            detail.Text = detailText;
            meter.SetResourceReference(Control.ForegroundProperty, r.Proximity == Proximity.VeryClose && r.Heard ? "GoodBrush" : "AccentBrush");
            AnimateTo(Math.Round(r.Closeness * 100));

            AutomationProperties.SetName(state, spoken);
            if (spoken != _announced && now - _announcedAt >= AnnounceEvery)
            {
                _announced = spoken;
                _announcedAt = now;
                (UIElementAutomationPeer.FromElement(state) ?? UIElementAutomationPeer.CreatePeerForElement(state))
                    ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
        }

        private void AnimateTo(double value)
        {
            if (value == _target) return;
            _target = value;
            meter.BeginAnimation(RangeBase.ValueProperty, new DoubleAnimation(value, TimeSpan.FromMilliseconds(300))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        }

        private static string Age(TimeSpan t) =>
            t.TotalSeconds < 60 ? $"{Math.Max(1, (int)t.TotalSeconds)} s" : $"{(int)t.TotalMinutes} min";
    }
}
