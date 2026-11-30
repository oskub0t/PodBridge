using PodBridge.App.Platform;
using PodBridge.Core.Ble;
using PodBridge.Core.Features;

namespace PodBridge.App;

/// <summary>
/// Walk-away lock (opt-in): leave wearing your AirPods → Windows locks. The decisions are all in
/// <see cref="WalkAwayLock"/> (Core); this part feeds it adverts, scanner state, connection, call
/// state and input idle time once a second, and calls LockWorkStation when it says so.
/// </summary>
internal sealed partial class AppController
{
    private WalkAwayLock _walkAway = null!;
    private long _walkAwayDelivered;
    private DateTimeOffset _walkAwayLastTick = DateTimeOffset.Now;

    private void InitWalkAway()
    {
        _walkAway = new WalkAwayLock(() => _cfg);
        _walkAway.Logged += (at, text) => EarLog(text, at);
        // A stop and restart between two ticks would otherwise go unnoticed.
        _ble.StoppedUnexpectedly += _ => _ui.BeginInvoke(() => _walkAway.ObserveScanning(false, DateTimeOffset.Now));
    }

    /// <summary>Every parsed AirPods advert, at any signal strength, before other filtering.</summary>
    private void WalkAwayOnAdvert(AirPodsStatus s)
    {
        if (s.ModelId == _cfg.MyModelId) _walkAway.ObserveMine(s);
        else _walkAway.ObserveAnyAdvert(s.Timestamp); // someone else's AirPods: proves scanning works
    }

    private void WalkAwayTick(DateTimeOffset now)
    {
        // Anything the scanner delivered since the last tick (any Apple device, filtered or not).
        // We only know it arrived after the previous tick, so that's the (conservative) time recorded.
        long delivered = _ble.Counts.Delivered;
        if (delivered != _walkAwayDelivered)
        {
            _walkAwayDelivered = delivered;
            _walkAway.ObserveAnyAdvert(_walkAwayLastTick);
        }
        _walkAwayLastTick = now;

        _walkAway.ObserveScanning(_ble.IsRunning, now);
        _walkAway.ObserveConnection(_connected, now);
        if (!_walkAway.Evaluate(now, UserSession.InputIdle, _calls.InCall)) return;

        bool ok = UserSession.Lock();
        Log.Write($"Walk-away lock: {(ok ? "locked this PC" : "LockWorkStation failed")}");
        if (!ok) EarLog("walk-away lock: Windows refused to lock the PC");
    }

    private string WalkAwayStatus() => _walkAway.Describe(DateTimeOffset.Now);
}
