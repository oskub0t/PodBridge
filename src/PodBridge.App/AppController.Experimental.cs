using System.Text;
using PodBridge.App.Platform;
using PodBridge.App.Ui;
using PodBridge.Core.Ble;
using PodBridge.Core.Features;

namespace PodBridge.App;

/// <summary>
/// Experimental features, both off by default (Settings → More → Experimental):
///
///   Slide clicker: while a slide show is in front, a stem press (media command over Bluetooth
///   AVRCP) becomes → / ←. Which channel Windows delivers those presses through is still unknown,
///   so every press and decision goes into the diagnostics timeline, and Settings has a test.
///
///   Find My AirPods: a warmer/colder meter per pod from the advert signal strength.
/// </summary>
internal sealed partial class AppController
{
    // Slide clicker
    private MediaPressListener? _presses;
    private ForegroundWindow? _foregroundWatch;
    private readonly PressDeduplicator _pressDedup = new();
    private readonly StemPressTest _pressTest = new();
    private ForegroundInfo? _foreground;
    private bool _slideShowInFront;

    // Find My AirPods
    private readonly PodFinder _finder = new();
    private FindPodsWindow? _finderWindow;
    private readonly HashSet<Pod> _finderHeard = [];

    /// <summary>Called once from the constructor.</summary>
    private void InitExperimental()
    {
        _tray.FindPodsRequested += OpenFinder;
        _tray.ShowFindPods = _cfg.FindMyPods;
    }

    /// <summary>Called every second from Tick: follows the switches within a second.</summary>
    private void UpdateExperimental(DateTimeOffset now)
    {
        _tray.ShowFindPods = _cfg.FindMyPods;
        if (!_cfg.FindMyPods) _finderWindow?.Close();

        if (_pressTest.CheckFinished(now))
            EarLog($"stem press test ended: {_pressTest.Status(now)}");
        bool listen = _cfg.PresentationClicker || _pressTest.IsRunning(now);
        if (listen && _presses is null) StartPressListener();
        else if (!listen && _presses is not null) StopPressListener();
        if (_presses is not null) RefreshForeground(); // safety net: full screen can change without a focus change
        if (_pressTest.HasResult) _settings?.ApplyStemPressTest(_pressTest.Status(now), _pressTest.IsRunning(now));
    }

    private void WireExperimental(SettingsWindow w)
    {
        w.StemPressTestClicked += StartStemPressTest;
        w.FindPodsClicked += OpenFinder;
        var now = DateTimeOffset.Now;
        if (_pressTest.HasResult) w.ApplyStemPressTest(_pressTest.Status(now), _pressTest.IsRunning(now));
    }

    private void DisposeExperimental()
    {
        StopPressListener();
        _finderWindow?.Close();
    }

    // ---------------- Slide clicker ----------------

    private void StartPressListener()
    {
        _presses = new MediaPressListener(_ui);
        _presses.Pressed += OnMediaPress;
        _foregroundWatch = new ForegroundWindow();
        _foregroundWatch.Changed += RefreshForeground;
        EarLog($"listening for stem presses: keyboard hook {_presses.KeyHookState}, shell hook {_presses.ShellHookState}");
        RefreshForeground();
    }

    private void StopPressListener()
    {
        if (_presses is null) return;
        _presses.Dispose();
        _presses = null;
        _foregroundWatch?.Dispose();
        _foregroundWatch = null;
        _slideShowInFront = false;
        _foreground = null;
        EarLog("stopped listening for stem presses");
    }

    private void RefreshForeground()
    {
        if (_presses is null) return;
        _foreground = ForegroundWindow.Read();
        bool slide = PresentationClicker.IsSlideShow(_foreground);
        if (slide != _slideShowInFront)
        {
            _slideShowInFront = slide;
            if (_cfg.PresentationClicker)
                EarLog(slide ? $"clicker: {PresentationClicker.Describe(_foreground)} in front → stem presses turn slides"
                             : $"clicker: slide show left the front ({PresentationClicker.Describe(_foreground)}) → presses left alone");
        }
        // The hook thread reads this when a media key arrives. The test never holds presses back.
        _presses.Swallow = _cfg.PresentationClicker && slide && !_pressTest.IsRunning(DateTimeOffset.Now);
    }

    private void StartStemPressTest()
    {
        var now = DateTimeOffset.Now;
        _pressTest.Start(now);
        EarLog($"stem press test started ({StemPressTest.Duration.TotalSeconds:0} s): press a stem on your AirPods");
        if (_presses is null) StartPressListener();
        else RefreshForeground(); // stop holding presses back while testing
        _settings?.ApplyStemPressTest(_pressTest.Status(now), true);
    }

    private void OnMediaPress(MediaPress p)
    {
        var now = DateTimeOffset.Now;
        string what = $"{StemPressTest.Name(p.Command)} as {StemPressTest.ChannelName(p.Channel)} [{p.Detail}]";
        bool isNew = _pressDedup.IsNew(p.Command, p.Channel, now);

        if (_pressTest.IsRunning(now))
        {
            _pressTest.Observe(p.Command, p.Channel, now);
            EarLog($"stem press test: received {what}{(isNew ? "" : " (same press, second path)")}");
            _settings?.ApplyStemPressTest(_pressTest.Status(now), true);
            return;
        }
        if (!isNew) { EarLog($"press: {what}: the same press again, through the second path → ignored"); return; }

        if (p.Channel == PressChannel.AppCommand) RefreshForeground(); // decide on what's in front right now
        string front = PresentationClicker.Describe(_foreground);
        var action = PresentationClicker.ActionFor(p.Command);
        // A media key the hook held back must turn into a slide key, or the press is lost. An app
        // command can't be held back, so it only turns slides while a slide show is in front.
        bool act = action != SlideAction.None &&
                   (p.Swallowed || (p.Channel == PressChannel.AppCommand && _cfg.PresentationClicker && _slideShowInFront));
        if (!act)
        {
            EarLog($"press: {what}, {front} in front → left alone");
            return;
        }
        bool sent = MediaPressListener.SendKey(PresentationClicker.KeyFor(action));
        string slide = action == SlideAction.NextSlide ? "NEXT SLIDE (→)" : "PREVIOUS SLIDE (←)";
        EarLog($"press: {what} in {front} → {slide}" +
               (sent ? "" : " but Windows refused the key (is PowerPoint running as administrator?)") +
               (p.Channel == PressChannel.AppCommand ? "; the media command also reached Windows (this path can't hold it back)" : ""));
    }

    // ---------------- Find My AirPods ----------------

    /// <summary>Called for every advert. Only your AirPods, at any signal strength, while the window is open.</summary>
    private void FeedFinder(AirPodsStatus s)
    {
        if (_finderWindow is null || s.ModelId != _cfg.MyModelId) return;
        if (_finder.Observe(s) is Pod pod && _finderHeard.Add(pod))
            EarLog($"find: first signal from the {pod.ToString().ToLower()} pod, {s.Rssi} dBm", s.Timestamp);
    }

    private void OpenFinder()
    {
        if (!_cfg.FindMyPods) return;
        if (_finderWindow is not null) { _finderWindow.Activate(); return; }
        _finder.Reset();
        _finderHeard.Clear();
        var w = new FindPodsWindow(now => (_finder.Read(Pod.Left, now), _finder.Read(Pod.Right, now)),
            learned: _cfg.MyModelId is not null);
        w.Closed += (_, _) =>
        {
            if (_finderWindow == w) _finderWindow = null;
            EarLog("find: window closed");
        };
        _finderWindow = w;
        EarLog("find: window opened");
        w.Show();
        w.Activate();
    }

    private void AppendExperimentalDiagnostics(StringBuilder sb)
    {
        var now = DateTimeOffset.Now;
        sb.AppendLine($"Experimental: slide clicker={_cfg.PresentationClicker} find my AirPods={_cfg.FindMyPods}");
        sb.AppendLine(_presses is null
            ? "  stem presses: not listening"
            : $"  stem presses: keyboard hook {_presses.KeyHookState}, shell hook {_presses.ShellHookState}, " +
              $"holding media keys back: {_presses.Swallow}; in front: {PresentationClicker.Describe(_foreground)}");
        if (_pressTest.HasResult) sb.AppendLine($"  stem press test: {_pressTest.Status(now)}");
        if (_finderWindow is not null)
            foreach (var pod in new[] { Pod.Left, Pod.Right })
                sb.AppendLine($"  find {pod}: {_finder.Read(pod, now)}");
    }
}
