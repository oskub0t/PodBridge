namespace PodBridge.Core.Battery;

/// <summary>How fast a pod drains (or charges), learned from the history.</summary>
/// <param name="MinutesPerPoint">Minutes per percentage point.</param>
/// <param name="MeasuredPoints">Percentage points of measured change behind it.</param>
/// <param name="Intervals">Measured step-to-step intervals behind it.</param>
public sealed record RateEstimate(double MinutesPerPoint, double MeasuredPoints, int Intervals)
{
    /// <summary>Enough data to show a number: at least two measured steps (three step changes).</summary>
    public bool Reliable => Intervals >= 2 && MeasuredPoints >= BatteryEstimator.MinPoints - 0.001;

    public double MinutesPer10 => MinutesPerPoint * 10;
}

public enum PodActivity { InUse, Idle, Charging }

/// <summary>A pod heard right now: what it's doing and what to expect.</summary>
public sealed record PodOutlook(BatteryPart Part, int Percent, PodActivity Activity, TimeSpan? TimeLeft, TimeSpan? ChargedIn);

/// <param name="TimeLeft">Worn pods: the lower of their estimates. Null when nobody wears them or
/// there isn't enough data yet.</param>
/// <param name="ChargedIn">Pods charging in the case: when both are full.</param>
/// <param name="Learning">A pod is worn but there's not enough history for an estimate yet.</param>
public sealed record BatteryOutlook(
    PodOutlook? Left, PodOutlook? Right,
    RateEstimate? LeftDrain, RateEstimate? RightDrain, RateEstimate? Charge,
    TimeSpan? TimeLeft, TimeSpan? ChargedIn, bool Learning)
{
    public static readonly BatteryOutlook None = new(null, null, null, null, null, null, null, false);

    /// <summary>"About 2 h 10 min left", "Charged in about 25 min", or null (show nothing).</summary>
    public string? Text =>
        TimeLeft is TimeSpan t ? BatteryEstimator.FormatTimeLeft(t)
        : ChargedIn is TimeSpan c ? BatteryEstimator.FormatChargedIn(c)
        : null;
}

/// <summary>
/// Time left, learned the way a phone does it but from what AirPods broadcast: 10 % steps.
///
/// The moment a pod's level steps down is the one precise thing we know, so the drain rate is
/// measured from one step to the next, only while the pod was worn, not charging and heard the whole
/// time. The first step of each session only starts the clock (where the level was inside its first
/// 10 % band is unknown). Steps from all sessions are blended, recent ones weighing more
/// (<see cref="HalfLife"/>, and the session going on now counts double), each pod on its own because
/// one usually works harder (the one with the active mic). Until there are at least two measured
/// steps nothing is shown, rather than a guess.
///
/// Charging works the same with steps up, while the case is open (a closed case doesn't advertise),
/// with a separate, slower rate above 80 % like every lithium cell.
/// </summary>
public static class BatteryEstimator
{
    public const double MinPoints = 20;
    public static readonly TimeSpan HalfLife = TimeSpan.FromDays(3);
    public static readonly TimeSpan LiveWindow = TimeSpan.FromSeconds(60);

    /// <summary>A step only counts if the pod was in an ear for most of it.</summary>
    private const double MinWornShare = 0.6;
    private const double CurrentSessionWeight = 2;
    private const int TopBand = 80;               // charging slows above this
    private const double DefaultTopFactor = 2.5;  // until the slow part has been seen

    // Plausible minutes per 10 %; anything outside is a glitch, not a rate.
    private const double MinDrain10 = 4, MaxDrain10 = 180;
    private const double MinCharge10 = 1, MaxCharge10 = 90;

    internal readonly record struct Interval(BatteryPart Part, DateTimeOffset At, double Points, double Minutes, bool Current, int Level);

    /// <summary>State of the run (drain or charge) the part is in at the end of the history.</summary>
    internal sealed record RunEnd(BatterySample Last, int? AnchorLevel, double MinutesSinceAnchor, double MinutesSinceStart);

    public static BatteryOutlook Estimate(BatteryHistory h, DateTimeOffset now)
    {
        var samples = h.Samples;
        var (lDrain, lEnd) = Walk(samples, BatteryPart.Left, charge: false, now);
        var (rDrain, rEnd) = Walk(samples, BatteryPart.Right, charge: false, now);
        var (lCharge, lcEnd) = Walk(samples, BatteryPart.Left, charge: true, now);
        var (rCharge, rcEnd) = Walk(samples, BatteryPart.Right, charge: true, now);

        var pooled = Rate(lDrain.Concat(rDrain), now, MinDrain10, MaxDrain10);
        var leftRate = Pick(Rate(lDrain, now, MinDrain10, MaxDrain10), pooled);
        var rightRate = Pick(Rate(rDrain, now, MinDrain10, MaxDrain10), pooled);

        var allCharge = lCharge.Concat(rCharge).ToList();
        var bulk = Rate(allCharge.Where(i => i.Level <= TopBand), now, MinCharge10, MaxCharge10);
        var top = Rate(allCharge.Where(i => i.Level > TopBand), now, MinCharge10, MaxCharge10 * 2);
        var charge = Rate(allCharge, now, MinCharge10, MaxCharge10 * 2);

        var left = Outlook(h, BatteryPart.Left, now, leftRate, lEnd, bulk, top, lcEnd);
        var right = Outlook(h, BatteryPart.Right, now, rightRate, rEnd, bulk, top, rcEnd);

        var worn = new[] { left, right }.Where(p => p?.Activity == PodActivity.InUse).ToList();
        TimeSpan? timeLeft = worn.Count > 0 && worn.All(p => p!.TimeLeft is not null) ? worn.Min(p => p!.TimeLeft) : null;
        var charging = new[] { left, right }.Where(p => p is { Activity: PodActivity.Charging, Percent: < 100 }).ToList();
        TimeSpan? chargedIn = charging.Count > 0 && charging.All(p => p!.ChargedIn is not null) ? charging.Max(p => p!.ChargedIn) : null;

        return new BatteryOutlook(left, right, leftRate, rightRate, charge, timeLeft, chargedIn,
            Learning: worn.Count > 0 && timeLeft is null);
    }

    private static RateEstimate? Pick(RateEstimate? own, RateEstimate? pooled) =>
        own is { Reliable: true } ? own : pooled is { Reliable: true } ? pooled : own ?? pooled;

    private static PodOutlook? Outlook(BatteryHistory h, BatteryPart part, DateTimeOffset now,
        RateEstimate? drain, RunEnd? drainEnd, RateEstimate? bulk, RateEstimate? top, RunEnd? chargeEnd)
    {
        if (h.Last(part) is not { } last || h.LastHeard(part) is not { } heard || now - heard > LiveWindow) return null;
        double half = HalfStep(h, part);
        int level = last.Percent;
        var activity = last.Charging ? PodActivity.Charging : last.InEar ? PodActivity.InUse : PodActivity.Idle;

        TimeSpan? timeLeft = null, chargedIn = null;
        if (activity == PodActivity.InUse && drain is { Reliable: true } && drainEnd is not null)
        {
            double m = drain.MinutesPerPoint;
            double hi = Math.Min(level + half, 100), lo = Math.Max(level - half, 0);
            // Just after a step we know where we are inside the band: at its top. Otherwise assume
            // the middle (or the very top when it says 100 %: straight off the charger).
            double start, since;
            if (drainEnd.AnchorLevel == level) (start, since) = (hi, drainEnd.MinutesSinceAnchor);
            else (start, since) = (level >= 100 ? 100 : level, drainEnd.MinutesSinceStart);
            double minutes = Math.Clamp(start * m - since, lo * m, hi * m);
            timeLeft = TimeSpan.FromMinutes(minutes);
        }
        else if (activity == PodActivity.Charging && level < 100 && chargeEnd is not null &&
                 (bulk is { Reliable: true } || top is { Reliable: true }))
        {
            double bulkM = bulk is { Reliable: true } ? bulk.MinutesPerPoint : top!.MinutesPerPoint / DefaultTopFactor;
            double topM = top is { Reliable: true } ? top.MinutesPerPoint : bulkM * DefaultTopFactor;
            double ToFull(double from) =>
                Math.Max(0, TopBand - from) * bulkM + (100 - Math.Max(from, TopBand)) * topM;
            double hi = ToFull(Math.Max(level - half, 0)), lo = ToFull(Math.Min(level + half, 100));
            double minutes = chargeEnd.AnchorLevel == level
                ? hi - chargeEnd.MinutesSinceAnchor
                : ToFull(level) - chargeEnd.MinutesSinceStart;
            chargedIn = TimeSpan.FromMinutes(Math.Clamp(minutes, lo, hi));
        }
        return new PodOutlook(part, level, activity, timeLeft, chargedIn);
    }

    /// <summary>Half a reporting step: 5 for the advert's 10 % steps, 0.5 for exact (1 %) readings.</summary>
    private static double HalfStep(BatteryHistory h, BatteryPart part) =>
        h.Samples.Any(s => s.Part == part && s.Percent % 10 != 0) ? 0.5 : 5;

    /// <summary>
    /// Goes through one part's samples and returns the measured step-to-step intervals, plus where
    /// the current run stands (null if the part isn't in such a run now).
    /// </summary>
    internal static (List<Interval> Intervals, RunEnd? End) Walk(
        IReadOnlyList<BatterySample> all, BatteryPart part, bool charge, DateTimeOffset now)
    {
        var found = new List<(DateTimeOffset At, double Points, double Minutes, int Run, int Level)>();
        BatterySample? prev = null;
        int run = 0;
        int? anchor = null;
        double used = 0, span = 0, sinceStart = 0;

        void Reset() { run++; anchor = null; used = span = sinceStart = 0; }

        foreach (var s in all)
        {
            if (s.Part != part) continue;
            if (prev is not { } p) { prev = s; continue; }
            prev = s;
            var dt = s.At - p.At;
            bool inRun = charge ? p.Charging && s.Charging : !p.Charging && !s.Charging;
            if (dt > BatteryHistory.MaxGap || !inRun) { Reset(); continue; }

            double minutes = dt.TotalMinutes;
            bool counts = charge || p.InEar;
            if (counts) { used += minutes; sinceStart += minutes; }
            span += minutes;

            int delta = charge ? s.Percent - p.Percent : p.Percent - s.Percent;
            if (delta > 0)
            {
                if (anchor is int a && used > 0 && used >= MinWornShare * span)
                    found.Add((s.At, Math.Abs(a - s.Percent), used, run, s.Percent));
                anchor = s.Percent;
                used = span = 0;
            }
            else if (delta < 0)
            {
                Reset(); // went the wrong way (a glitch, or charged a moment): start over
            }
        }

        RunEnd? end = null;
        if (prev is { } last && (charge ? last.Charging : !last.Charging))
        {
            var tail = now - last.At;
            double extra = tail > TimeSpan.Zero && tail <= BatteryHistory.MaxGap && (charge || last.InEar) ? tail.TotalMinutes : 0;
            end = new RunEnd(last, anchor, used + extra, sinceStart + extra);
        }
        bool live = end is not null && now - end.Last.At <= BatteryHistory.MaxGap;
        var intervals = found.Select(f => new Interval(part, f.At, f.Points, f.Minutes, live && f.Run == run, f.Level)).ToList();
        return (intervals, end);
    }

    /// <summary>Recency-weighted minutes per point; null without any plausible interval.</summary>
    internal static RateEstimate? Rate(IEnumerable<Interval> intervals, DateTimeOffset now, double min10, double max10)
    {
        double wMinutes = 0, wPoints = 0;
        var points = new double[3];
        var counts = new int[3];
        foreach (var i in intervals)
        {
            if (i.Points <= 0) continue;
            double per10 = i.Minutes * 10 / i.Points;
            if (per10 < min10 || per10 > max10) continue;
            double ageDays = Math.Max(0, (now - i.At).TotalDays);
            double w = Math.Pow(0.5, ageDays / HalfLife.TotalDays) * (i.Current ? CurrentSessionWeight : 1);
            wMinutes += w * i.Minutes;
            wPoints += w * i.Points;
            points[(int)i.Part] += i.Points;
            counts[(int)i.Part]++;
        }
        // "Enough data" is judged per pod: both pods stepping together is one observation, not two.
        return wPoints <= 0 ? null : new RateEstimate(wMinutes / wPoints, points.Max(), counts.Max());
    }

    // ---------------- Wording ----------------

    /// <summary>Rounded like a person would say it: 5-minute steps under an hour, 10 under five
    /// hours, half hours beyond.</summary>
    public static int RoundMinutes(TimeSpan t)
    {
        double m = Math.Max(0, t.TotalMinutes);
        int step = m < 57.5 ? 5 : m < 295 ? 10 : 30;
        return (int)(Math.Round(m / step, MidpointRounding.AwayFromZero) * step);
    }

    public static string Describe(int minutes) => minutes switch
    {
        < 60 => $"{minutes} min",
        _ when minutes % 60 == 0 => $"{minutes / 60} h",
        _ => $"{minutes / 60} h {minutes % 60} min",
    };

    public static string FormatTimeLeft(TimeSpan t) =>
        t.TotalMinutes < 10 ? "Less than 10 min left" : $"About {Describe(RoundMinutes(t))} left";

    public static string FormatChargedIn(TimeSpan t) =>
        t.TotalMinutes < 5 ? "Almost fully charged" : $"Charged in about {Describe(RoundMinutes(t))}";
}
