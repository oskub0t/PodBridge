using PodBridge.Core.Ble;

namespace PodBridge.Core.Features;

/// <summary>
/// "Walk-away lock": you leave the PC wearing your AirPods → Windows locks, like Dynamic Lock but
/// driven by the AirPods. Opt-in. A wrong lock is much worse than a missed one, so every rule leans
/// towards NOT locking:
///
/// ARMED only when, at the moment your AirPods were last heard nearby,
///  - an AirPod was in an ear (an advert from a pod OUT of the case saying so, within
///    <see cref="WornFreshness"/> of that last nearby advert): a closed case, pods in the case, or
///    both out of your ears never lock (last known state wins);
///  - they had been worn for at least <see cref="MinWorn"/> without being put away, so a pair of
///    the same model walking past (BLE can't tell identical models apart) can't arm it;
///  - they were connected to this PC within <see cref="ConnectedWithin"/>: the Bluetooth connection
///    is the only thing that proves they're YOUR AirPods and not a colleague's identical pair.
///
/// TRIGGERS when, while armed, nothing from them at or above the "nearby" level arrives for the
/// chosen delay. "Nearby" is MinRssi, or lower if your usual worn signal is weak (usual − 15 dB), so
/// it never gets stricter than the rest of PodBridge. Weaker adverts don't count as nearby; any one
/// nearby advert restarts the clock, so a flickering signal shorter than the delay never locks.
///
/// GUARDS, checked when the delay is up:
///  - input on this PC after the AirPods went quiet → someone is using it: this departure is
///    dropped (no lock until they're heard nearby again);
///  - scanning: the time without adverts restarts whenever scanning wasn't running, after a gap
///    in checks (sleep), and when the feature is turned on; and the scanner must have heard
///    SOMETHING (any device, or your AirPods below the nearby level) at least
///    <see cref="LivenessLead"/> after they went quiet (when worn AirPods would have been heard
///    several times over), and at least that long ago (so when a stalled scanner comes back, your
///    AirPods get time to show up first). Silence from a stalled scanner is not "walked away".
///    Somewhere with no other Bluetooth devices and an abrupt loss of signal this means no lock
///    (a missed lock, by design);
///  - in a call: paused, and the time without adverts restarts when the call ends (like a scanning
///    pause). Calls are where the radio is busiest (hands-free audio competes with BLE scanning, so
///    adverts can thin out) and where people sit still without touching the keyboard; a lock
///    mid-call or mid-screen-share is disruptive. Restarting the wait (rather than locking the
///    moment the call ends) gives the scanner time to hear AirPods that were there all along. If
///    you really walked away, the call audio drops anyway and the lock follows the delay after the
///    call ends. This applies whatever app is in the foreground: "a call app holds the mic" is the
///    signal PodBridge already trusts (it also covers calls in a background window, and needs no
///    foreground-window watching).
///  - one lock per departure: after locking (or dropping a departure) nothing happens until the
///    AirPods are heard nearby again; they then re-arm once worn for <see cref="MinWorn"/>.
///
/// Pure logic: fed with adverts, scanner state, input idle time, call state and "now". Every
/// decision is reported through <see cref="Logged"/> for the diagnostics timeline.
/// </summary>
public sealed class WalkAwayLock
{
    /// <summary>Delay choices offered in Settings, in seconds.</summary>
    public static readonly int[] DelayChoices = [10, 30, 60, 120];
    public const int DefaultDelaySeconds = 30;

    public TimeSpan MinWorn { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan WornFreshness { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan ConnectedWithin { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan LivenessLead { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Checks normally come every second; a longer gap means the PC slept or the app hung.</summary>
    public TimeSpan MaxCheckGap { get; init; } = TimeSpan.FromSeconds(5);
    public int UsualMarginDb { get; init; } = 15;

    private const int UsualSamples = 60;
    private const int UsualMinSamples = 10;

    private readonly Func<PodBridgeConfig> _config;
    private readonly EarStateMerger _ears = new();
    private readonly Queue<short> _wornRssi = new();

    private DateTimeOffset? _lastNear, _lastWorn, _wornSince, _floor, _heardAfterQuiet, _lastCheck, _lastConnected;
    private short _lastNearRssi;
    private string? _notWornReason;   // why the last nearby state was "not worn"
    private bool _armedLogged;         // the last armed state written to the log
    private bool _done;                // locked, or departure dropped: wait until they're back
    private bool _locked;
    private string? _decision;         // last decision logged for this quiet period
    private bool _scanning = true, _enabled, _inCall;

    public WalkAwayLock(Func<PodBridgeConfig> config) => _config = config;

    /// <summary>A decision for the diagnostics timeline: when, and what.</summary>
    public event Action<DateTimeOffset, string>? Logged;

    public static TimeSpan DelayFor(PodBridgeConfig c) => TimeSpan.FromSeconds(Math.Clamp(c.WalkAwayLockSeconds, 10, 600));

    /// <summary>Median signal of your worn AirPods while nearby; null until enough samples.</summary>
    public short? UsualRssi =>
        _wornRssi.Count < UsualMinSamples ? null : _wornRssi.Order().ElementAt(_wornRssi.Count / 2);

    /// <summary>Adverts at or above this count as "nearby".</summary>
    public short NearRssi
    {
        get
        {
            short min = _config().MinRssi;
            return UsualRssi is short usual ? (short)Math.Min(min, usual - UsualMarginDb) : min;
        }
    }

    /// <summary>The silence clock starts here: last nearby advert, or a later restart point.</summary>
    private DateTimeOffset? QuietSince =>
        _lastNear is DateTimeOffset n ? (_floor is DateTimeOffset f && f > n ? f : n) : null;

    /// <summary>An advert with YOUR model ID, at any signal strength.</summary>
    public void ObserveMine(AirPodsStatus s)
    {
        var at = s.Timestamp;
        if (s.Rssi < NearRssi) { Heard(at); return; } // too weak to be "with you", but proves scanning works

        var cfg = _config();
        bool enabled = cfg.WalkAwayLock;
        var delay = DelayFor(cfg);
        if (_done || (_lastNear is DateTimeOffset prev && at - prev >= delay))
        {
            // Back after a quiet period (or after a lock): start over, like a fresh arrival.
            if (enabled && (_done || _decision is not null))
                Log(at, _locked
                    ? $"walk-away lock: your AirPods are back ({s.Rssi} dBm) → re-arms once worn for {Format(MinWorn)}"
                    : $"walk-away lock: your AirPods are back nearby ({s.Rssi} dBm)");
            _done = _locked = false;
            _wornSince = _lastWorn = null;
            _ears.Reset();
        }
        _decision = null;
        _lastNear = at;
        _lastNearRssi = s.Rssi;
        _heardAfterQuiet = null;

        int count = _ears.Observe(s); // a pod in the case only speaks for itself
        bool advertiserIsLeft = (s.RawStatus & 0x20) != 0;
        bool advertiserCharging = advertiserIsLeft ? s.LeftCharging : s.RightCharging;
        bool fromCase = LidTracker.FromPodInCase(s) || advertiserCharging;
        bool lidClosed = LidTracker.FromPodInCase(s) && !LidTracker.IsOpen(s);

        if (lidClosed || count == 0)
        {
            _notWornReason = lidClosed ? "in the case, lid closed" : fromCase ? "in the case" : "out of your ears";
            _wornSince = _lastWorn = null;
        }
        else if (!fromCase && s.InEarCount >= 1)
        {
            _notWornReason = null;
            _wornSince ??= at;
            _lastWorn = at;
            // Learn the usual level only from adverts PodBridge trusts anyway (≥ MinRssi), so a lowered
            // "nearby" level can't feed back into itself and drift down.
            if (s.Rssi >= cfg.MinRssi)
            {
                _wornRssi.Enqueue(s.Rssi);
                while (_wornRssi.Count > UsualSamples) _wornRssi.Dequeue();
            }
        }
        // else: a pod in the open case while the other is still worn: says nothing new.

        bool armed = WornLongEnough && ConnectedRecently(at);
        if (enabled && armed != _armedLogged)
            Log(at, armed
                ? $"walk-away lock ARMED: worn {Format(_lastWorn!.Value - _wornSince!.Value)}, {s.Rssi} dBm; " +
                  $"locks after {Format(delay)} with nothing ≥ {NearRssi} dBm"
                : $"walk-away lock disarmed: {NotArmedReason(at)}");
        _armedLogged = enabled && armed;
    }

    /// <summary>Anything the scanner delivered (other devices, other AirPods), at or after <paramref name="at"/>.</summary>
    public void ObserveAnyAdvert(DateTimeOffset at) => Heard(at);

    /// <summary>Scanner state, checked every second and on Windows' "stopped" event.</summary>
    public void ObserveScanning(bool running, DateTimeOffset now)
    {
        if (!running)
        {
            if (_scanning && _enabled && _armedLogged && !_done)
                Log(now, "walk-away lock: Bluetooth scanning stopped → time without adverts restarts once it runs again");
            MoveFloor(now);
        }
        _scanning = running;
    }

    /// <summary>Whether the AirPods are connected to this PC right now (checked every second).</summary>
    public void ObserveConnection(bool connected, DateTimeOffset now)
    {
        if (connected) _lastConnected = now;
    }

    /// <summary>Called every second. True = lock the PC now.</summary>
    /// <param name="inputIdle">Time since the last keyboard/mouse input on this PC.</param>
    /// <param name="inCall">A call app is using the microphone.</param>
    public bool Evaluate(DateTimeOffset now, TimeSpan inputIdle, bool inCall)
    {
        var cfg = _config();
        var delay = DelayFor(cfg);
        if (_lastCheck is DateTimeOffset prev && (now < prev || now - prev > MaxCheckGap))
        {
            MoveFloor(now);
            if (cfg.WalkAwayLock && _armedLogged && !_done)
                Log(now, $"walk-away lock: no check for {Format(now - prev)} (PC asleep?) → waiting {Format(delay)} afresh");
        }
        _lastCheck = now;

        if (!cfg.WalkAwayLock)
        {
            _enabled = false;
            _armedLogged = false;
            MoveFloor(now); // turning it on later starts a fresh wait
            return false;
        }
        if (!_enabled)
        {
            _enabled = true;
            MoveFloor(now);
            bool armed = _lastNear is DateTimeOffset n && WornLongEnough && ConnectedRecently(n);
            _armedLogged = armed;
            Log(now, $"walk-away lock on ({Format(delay)}): {(armed ? "ARMED" : $"not armed ({NotArmedReason(_lastNear ?? now)})")}");
        }
        if (!_scanning) MoveFloor(now);
        if (inCall)
        {
            if (!_inCall && _armedLogged && !_done)
                Log(now, $"walk-away lock: in a call → paused; if your AirPods are away, locks {Format(delay)} after it ends");
            MoveFloor(now);
        }
        _inCall = inCall;
        if (_done || QuietSince is not DateTimeOffset quiet) return false;

        var silence = now - quiet;
        if (silence < delay) return false;
        string lead = $"nothing ≥ {NearRssi} dBm from your AirPods for {Format(silence)}";

        if (NotArmedReason(_lastNear!.Value) is string why)
        {
            Decide(now, $"walk-away lock: {lead}; no lock: {why}");
            return false;
        }
        var lastInput = now - inputIdle;
        if (lastInput > quiet)
        {
            _done = true;
            Log(now, $"walk-away lock: {lead}, but this PC was used {Format(inputIdle)} ago → no lock; " +
                     "waiting for your AirPods to come back");
            return false;
        }
        if (_heardAfterQuiet is not DateTimeOffset heard || now - heard < LivenessLead)
        {
            Decide(now, $"walk-away lock: {lead}; waiting: Bluetooth scanning hasn't heard anything else since, " +
                        "so a scanning stall can't be ruled out");
            return false;
        }

        _done = _locked = true;
        Log(now, $"WALKED AWAY: worn when last heard nearby ({_lastNearRssi} dBm), {lead}, " +
                 $"PC idle {Format(inputIdle)} → LOCKING this PC");
        return true;
    }

    /// <summary>One line for diagnostics.</summary>
    public string Describe(DateTimeOffset now)
    {
        var cfg = _config();
        if (!cfg.WalkAwayLock) return "off";
        var delay = DelayFor(cfg);
        string state =
            _locked ? "locked for this departure; waiting for your AirPods to come back"
            : _done ? "this departure skipped (PC in use); waiting for your AirPods to come back"
            : _lastNear is not DateTimeOffset n ? "not armed (AirPods not heard nearby yet)"
            : NotArmedReason(n) is string why ? $"not armed ({why})"
            : "ARMED";
        string near = _lastNear is DateTimeOffset l
            ? $"last nearby {Format(now - l)} ago at {_lastNearRssi} dBm"
            : "never nearby";
        string worn = _wornSince is DateTimeOffset since && _lastWorn is DateTimeOffset w ? $", worn {Format(w - since)}" : "";
        string conn = _lastConnected is DateTimeOffset c ? $"connected {Format(now - c)} ago" : "never connected";
        return $"on, after {Format(delay)}; {state}; nearby = ≥ {NearRssi} dBm" +
               $" (usual worn {(UsualRssi is short u ? $"{u} dBm" : "not learned yet")}); {near}{worn}; {conn}" +
               $"{(_scanning ? "" : "; scanning stopped")}{(_inCall ? "; paused (in a call)" : "")}";
    }

    private bool WornLongEnough =>
        _wornSince is DateTimeOffset since && _lastWorn is DateTimeOffset worn && worn - since >= MinWorn;

    private bool ConnectedRecently(DateTimeOffset at) =>
        _lastConnected is DateTimeOffset c && at - c <= ConnectedWithin;

    /// <summary>Why it isn't armed, judged at the last nearby advert; null if armed.</summary>
    private string? NotArmedReason(DateTimeOffset lastNear)
    {
        if (_wornSince is not DateTimeOffset since || _lastWorn is not DateTimeOffset worn)
            return _notWornReason is string r ? $"last seen {r}" : "not seen in an ear yet";
        if (worn - since < MinWorn)
            return $"worn only {Format(worn - since)} (needs {Format(MinWorn)})";
        if (lastNear - worn > WornFreshness)
            return "not in an ear when last heard nearby";
        if (!ConnectedRecently(lastNear))
            return "not connected to this PC (needed to tell them from an identical pair nearby)";
        return null;
    }

    private void Heard(DateTimeOffset at)
    {
        // The first advert well after they went quiet. One a moment after their last advert proves
        // little: a scanner that stalls stops everything, and other devices advertise more often.
        if (_heardAfterQuiet is null && QuietSince is DateTimeOffset q && at - q >= LivenessLead) _heardAfterQuiet = at;
    }

    private void MoveFloor(DateTimeOffset now)
    {
        if (_floor is null || now > _floor) _floor = now;
        if (_heardAfterQuiet is DateTimeOffset h && h <= now) _heardAfterQuiet = null;
    }

    /// <summary>Logs a waiting/no-lock decision once per quiet period (and again if it changes).</summary>
    private void Decide(DateTimeOffset now, string text)
    {
        // Compare without the running duration so the same reason isn't logged every second.
        string key = text[(text.IndexOf(';') + 1)..];
        if (key == _decision) return;
        _decision = key;
        Log(now, text);
    }

    private void Log(DateTimeOffset at, string text) => Logged?.Invoke(at, text);

    private static string Format(TimeSpan t) =>
        t >= TimeSpan.FromMinutes(2) ? $"{t.TotalMinutes:0} min" : $"{t.TotalSeconds:0} s";
}
