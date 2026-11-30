using PodBridge.Core.Ble;

namespace PodBridge.Core.Features;

public enum Pod { Left, Right }

public enum Warmth { Steady, Warmer, Colder }

public enum Proximity { Far, Nearby, Close, VeryClose }

/// <summary>One pod's state for the finder.</summary>
/// <param name="Heard">An advert arrived within <see cref="PodFinder.NotHeardAfter"/>.</param>
/// <param name="Rssi">Smoothed signal in dBm; null if never heard (or forgotten).</param>
/// <param name="Closeness">0 = at or below the floor, 1 = at or above the ceiling; 0 when not heard.</param>
/// <param name="SinceLast">Time since the last advert; null if never heard.</param>
public sealed record PodReading(bool Heard, double? Rssi, double Closeness, Proximity Proximity, Warmth Trend, TimeSpan? SinceLast)
{
    public static readonly PodReading Never = new(false, null, 0, Proximity.Far, Warmth.Steady, null);
}

/// <summary>
/// Smooths one pod's signal strength. A median of the last three readings drops single outliers (a
/// reflection, a hand over the antenna) but lets a real change through by the second reading. Then
/// two time-based exponential moving averages: a fast one (~2 s) for the meter and a slow one (~6 s)
/// to tell "warmer" from "colder". Time-based, because adverts don't arrive evenly (~130 ms with
/// the lid open, ~750 ms worn, irregular when alone).
/// </summary>
public sealed class PodSignal
{
    public static readonly TimeSpan FastTau = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan SlowTau = TimeSpan.FromSeconds(6);
    /// <summary>Fast vs slow average difference that counts as moving closer or away.</summary>
    public const double TrendDb = 3;

    private double _fast, _slow;
    private readonly Queue<short> _recent = new(3);
    private DateTimeOffset? _last;
    private Proximity _proximity;

    public DateTimeOffset? LastHeard => _last;

    public void Observe(short rssi, DateTimeOffset at)
    {
        if (_last is not { } last || at - last > PodFinder.NotHeardAfter)
        {
            // First reading, or back after a gap: the old average says nothing about where it is now.
            _fast = _slow = rssi;
            _recent.Clear();
            _recent.Enqueue(rssi);
            _last = at;
            _proximity = BandFor(PodFinder.Closeness(rssi), null);
            return;
        }
        if (at < last) return; // out of order: ignore
        double dt = Math.Max((at - last).TotalSeconds, 0.02);
        if (_recent.Count == 3) _recent.Dequeue();
        _recent.Enqueue(rssi);
        double sample = Median(_recent);
        _fast += (sample - _fast) * (1 - Math.Exp(-dt / FastTau.TotalSeconds));
        _slow += (sample - _slow) * (1 - Math.Exp(-dt / SlowTau.TotalSeconds));
        _last = at;
        _proximity = BandFor(PodFinder.Closeness(_fast), _proximity);
    }

    public PodReading Read(DateTimeOffset now)
    {
        if (_last is not { } last) return PodReading.Never;
        var since = now - last;
        if (since > PodFinder.NotHeardAfter)
            return new PodReading(false, _fast, 0, Proximity.Far, Warmth.Steady, since);
        double diff = _fast - _slow;
        var trend = diff > TrendDb ? Warmth.Warmer : diff < -TrendDb ? Warmth.Colder : Warmth.Steady;
        return new PodReading(true, _fast, PodFinder.Closeness(_fast), _proximity, trend, since);
    }

    public void Reset() => _last = null;

    private static double Median(Queue<short> values)
    {
        var v = values.Order().ToArray();
        return v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2.0;
    }

    private static readonly double[] Bounds = [0.3, 0.55, 0.8]; // Far | Nearby | Close | VeryClose
    private const double Hysteresis = 0.03;                      // ≈1.5 dB: no flicker on a boundary

    /// <summary>Proximity band for a closeness, sticking to <paramref name="previous"/> near a boundary.</summary>
    public static Proximity BandFor(double closeness, Proximity? previous)
    {
        var raw = (Proximity)Bounds.Count(b => closeness >= b);
        if (previous is not { } p || raw == p) return raw;
        // Only leave the current band once clearly past its edge.
        double edge = raw > p ? Bounds[(int)p] : Bounds[(int)p - 1];
        return Math.Abs(closeness - edge) >= Hysteresis ? raw : p;
    }
}

/// <summary>
/// "Find a lost pod": a warmer/colder meter per pod. Both pods advertise alternately; status bit
/// 0x20 says which one sent the advert (set = left). Pods in a closed case don't advertise.
/// Feed it only your own AirPods' adverts (same model ID), at any signal strength.
/// </summary>
public sealed class PodFinder
{
    public const double FloorDbm = -90, CeilingDbm = -40;
    public static readonly TimeSpan NotHeardAfter = TimeSpan.FromSeconds(4);

    private readonly PodSignal _left = new(), _right = new();

    public static Pod AdvertisingPod(AirPodsStatus s) => (s.RawStatus & 0x20) != 0 ? Pod.Left : Pod.Right;

    /// <summary>Windows reports -127 dBm when it has no reading; anything outside this range isn't a signal.</summary>
    public static bool IsUsable(short rssi) => rssi is > -120 and < 0;

    public static double Closeness(double rssi) => Math.Clamp((rssi - FloorDbm) / (CeilingDbm - FloorDbm), 0, 1);

    /// <returns>The pod the advert was counted for, or null if it carried no usable signal.</returns>
    public Pod? Observe(AirPodsStatus s)
    {
        if (!IsUsable(s.Rssi)) return null;
        var pod = AdvertisingPod(s);
        (pod == Pod.Left ? _left : _right).Observe(s.Rssi, s.Timestamp);
        return pod;
    }

    public PodReading Read(Pod pod, DateTimeOffset now) => (pod == Pod.Left ? _left : _right).Read(now);

    public void Reset() { _left.Reset(); _right.Reset(); }
}
