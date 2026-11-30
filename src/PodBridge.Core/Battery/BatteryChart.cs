using System.Text;

namespace PodBridge.Core.Battery;

public enum ChartSeries { AirPods, Case }

/// <summary>One bar: a slot of time and the level during it (null = not heard then).</summary>
public sealed record ChartSlot(DateTimeOffset Start, DateTimeOffset End, int? Percent, bool Charging);

/// <summary>What the 24-hour chart draws, in time order.</summary>
public sealed record ChartData(ChartSeries Series, DateTimeOffset From, DateTimeOffset To, IReadOnlyList<ChartSlot> Slots)
{
    public bool HasAny => Slots.Any(s => s.Percent is not null);

    /// <summary>Times for axis labels: every <paramref name="every"/> on the clock (local midnight-aligned).</summary>
    public IEnumerable<DateTimeOffset> Ticks(TimeSpan every)
    {
        var first = new DateTimeOffset(From.Date, From.Offset);
        for (var t = first; t <= To; t += every)
            if (t >= From) yield return t;
    }
}

/// <summary>
/// Turns the history into bars for the last 24 hours, like the iPhone's battery chart: one bar per
/// slot (default 30 min), showing the level at the end of the slot. For the AirPods that's the lower
/// pod, and the slot counts as charging if that pod was charging. Slots in which the AirPods weren't
/// heard stay empty, rather than inventing a level.
/// </summary>
public static class BatteryChart
{
    public static readonly TimeSpan DefaultSpan = TimeSpan.FromHours(24);
    public static readonly TimeSpan DefaultSlot = TimeSpan.FromMinutes(30);

    public static ChartData Build(BatteryHistory h, ChartSeries series, DateTimeOffset now,
        TimeSpan? span = null, TimeSpan? slot = null)
    {
        var length = slot ?? DefaultSlot;
        int count = (int)Math.Round((span ?? DefaultSpan) / length);
        // Slots line up with the local clock (…, 14:00, 14:30, …); the last one holds "now".
        long ticks = now.DateTime.Ticks / length.Ticks * length.Ticks;
        var lastStart = new DateTimeOffset(new DateTime(ticks), now.Offset);
        var from = lastStart - length * (count - 1);

        BatteryPart[] parts = series == ChartSeries.Case ? [BatteryPart.Case] : [BatteryPart.Left, BatteryPart.Right];
        var slots = new List<ChartSlot>(count);
        var samples = h.Samples;
        for (int k = 0; k < count; k++)
        {
            var start = from + length * k;
            var end = start + length;
            var at = end < now ? end : now;
            int? best = null;
            bool charging = false;
            foreach (var part in parts)
            {
                if (LevelAt(samples, part, start, at) is not { } s) continue;
                if (best is null || s.Percent < best || (s.Percent == best && !s.Charging))
                {
                    best = s.Percent;
                    charging = s.Charging;
                }
            }
            slots.Add(new ChartSlot(start, end, best, charging));
        }
        return new ChartData(series, from, from + length * count, slots);
    }

    /// <summary>
    /// The part's reading at <paramref name="at"/>: the last sample in the slot, or one shortly
    /// before it if the part was heard all along (no gap).
    /// </summary>
    private static BatterySample? LevelAt(IReadOnlyList<BatterySample> samples, BatteryPart part,
        DateTimeOffset slotStart, DateTimeOffset at)
    {
        int i = UpperBound(samples, at) - 1;
        for (; i >= 0; i--)
        {
            var s = samples[i];
            if (at - s.At > BatteryHistory.MaxGap && s.At < slotStart) return null; // nothing recent
            if (s.Part != part) continue;
            if (s.At >= slotStart || at - s.At <= BatteryHistory.MaxGap) return s;
            return null;
        }
        return null;
    }

    /// <summary>Index of the first sample later than <paramref name="t"/> (samples are in time order).</summary>
    private static int UpperBound(IReadOnlyList<BatterySample> samples, DateTimeOffset t)
    {
        int lo = 0, hi = samples.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (samples[mid].At <= t) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    /// <summary>
    /// What a screen reader says for the chart: the level every few hours, charging periods, and
    /// the latest level. <paramref name="time"/> formats a clock time in the user's style.
    /// </summary>
    public static string Describe(ChartData d, Func<DateTimeOffset, string> time, TimeSpan? every = null)
    {
        string what = d.Series == ChartSeries.Case ? "Case battery" : "AirPods battery";
        if (!d.HasAny) return $"{what} over the last 24 hours: no readings yet.";

        var step = every ?? TimeSpan.FromHours(3);
        var parts = new List<string>();
        var marks = d.Ticks(step).ToHashSet();
        ChartSlot? runStart = null, runLast = null;
        foreach (var s in d.Slots)
        {
            bool charging = s.Percent is not null && s.Charging;
            if (charging) { runStart ??= s; runLast = s; }
            else if (runStart is not null)
            {
                parts.Add($"charging {time(runStart.Start)} to {time(runLast!.End)}");
                runStart = runLast = null;
            }
            if (!charging && s.Percent is int p && marks.Contains(s.End)) parts.Add($"{p} % at {time(s.End)}");
        }
        if (runStart is not null) parts.Add($"charging since {time(runStart.Start)}");
        var latest = d.Slots.Last(s => s.Percent is not null);
        var sb = new StringBuilder($"{what} over the last 24 hours");
        if (parts.Count > 0) sb.Append(": ").Append(string.Join(", ", parts));
        sb.Append(latest == d.Slots[^1] ? $". Now {latest.Percent} %" : $". Last heard {time(latest.End)}, {latest.Percent} %");
        return sb.Append('.').ToString();
    }
}
