using PodBridge.Core.Battery;
using PodBridge.Core.Ble;

namespace PodBridge.Core.Tests;

/// <summary>
/// Simulates a pair of AirPods over time and feeds what they'd advertise into a history:
/// true levels as doubles, quantised to the 10 % steps the advert carries.
/// </summary>
internal sealed class PodSim
{
    public readonly BatteryHistory History = new();
    public DateTimeOffset Now;
    public double Left = 100, Right = 100, Case = 80;
    public bool LeftInEar, RightInEar, LeftCharging, RightCharging, CaseOpen = true;
    public Func<double, int> Quantise = v => (int)(Math.Round(v / 10, MidpointRounding.AwayFromZero) * 10);
    public TimeSpan Every = TimeSpan.FromSeconds(30);

    public PodSim(DateTimeOffset start) => Now = start;

    private void Advertise(bool podsHeard, bool caseHeard) =>
        History.Observe(new AirPodsStatus(0x2720,
            podsHeard ? Quantise(Left) : null, podsHeard ? Quantise(Right) : null, caseHeard ? Quantise(Case) : null,
            LeftCharging, RightCharging, false, LeftInEar, RightInEar, -50, Now));

    /// <summary>Both (or the given) pods in ears, draining at their own minutes per 10 %.</summary>
    public PodSim Wear(TimeSpan d, double leftMin10, double rightMin10, bool left = true, bool right = true)
    {
        (LeftInEar, RightInEar, LeftCharging, RightCharging) = (left, right, false, false);
        return Run(d, left ? -10 / leftMin10 : 0, right ? -10 / rightMin10 : 0, pods: true, caseHeard: false);
    }

    /// <summary>Pods in the open case, charging at minutes per 10 %.</summary>
    public PodSim Charge(TimeSpan d, double min10)
    {
        (LeftInEar, RightInEar, LeftCharging, RightCharging) = (false, false, true, true);
        return Run(d, 10 / min10, 10 / min10, pods: true, caseHeard: true);
    }

    /// <summary>Out of the case on the desk: heard, not worn, draining slowly.</summary>
    public PodSim Idle(TimeSpan d, double min10)
    {
        (LeftInEar, RightInEar, LeftCharging, RightCharging) = (false, false, false, false);
        return Run(d, -10 / min10, -10 / min10, pods: true, caseHeard: false);
    }

    /// <summary>Not heard at all (used with the phone, or the case shut); levels still change.</summary>
    public PodSim Away(TimeSpan d, double leftDelta, double rightDelta)
    {
        Now += d;
        Left = Math.Clamp(Left + leftDelta, 0, 100);
        Right = Math.Clamp(Right + rightDelta, 0, 100);
        return this;
    }

    private PodSim Run(TimeSpan d, double leftPerMin, double rightPerMin, bool pods, bool caseHeard)
    {
        var end = Now + d;
        while (Now < end)
        {
            Advertise(pods, caseHeard);
            double m = Every.TotalMinutes;
            Left = Math.Clamp(Left + leftPerMin * m, 0, 100);
            Right = Math.Clamp(Right + rightPerMin * m, 0, 100);
            Now += Every;
        }
        Advertise(pods, caseHeard);
        return this;
    }

    public BatteryOutlook Outlook() => BatteryEstimator.Estimate(History, Now);
}

public class BatteryHistoryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);

    private static AirPodsStatus S(DateTimeOffset t, int? l, int? r, int? c = null, bool lEar = false, bool rEar = false,
        bool lChg = false, bool rChg = false, ushort model = 0x2720) =>
        new(model, l, r, c, lChg, rChg, false, lEar, rEar, -50, t);

    [Fact]
    public void Records_changes_and_a_heartbeat_not_every_advert()
    {
        var h = new BatteryHistory();
        for (int sec = 0; sec <= 30 * 60; sec++) h.Observe(S(T0.AddSeconds(sec), 80, 70, lEar: true, rEar: true));
        // First reading + heartbeats at 10, 20 and 30 min, per pod; the case was never heard.
        Assert.Equal(4, h.Samples.Count(s => s.Part == BatteryPart.Left));
        Assert.Equal(4, h.Samples.Count(s => s.Part == BatteryPart.Right));
        Assert.DoesNotContain(h.Samples, s => s.Part == BatteryPart.Case);

        Assert.True(h.Observe(S(T0.AddMinutes(31), 70, 70, lEar: true, rEar: true))); // a step is recorded at once
        Assert.Equal(70, h.Last(BatteryPart.Left)!.Value.Percent);
    }

    [Fact]
    public void A_flapping_in_ear_bit_is_ignored_and_a_real_change_is_dated_when_first_seen()
    {
        var h = new BatteryHistory();
        h.Observe(S(T0, 80, 80, lEar: true, rEar: true));
        for (int sec = 1; sec < 120; sec++) // in-case-style garbage: flips every second
            h.Observe(S(T0.AddSeconds(sec), 80, 80, lEar: sec % 2 == 0, rEar: true));
        Assert.Single(h.Samples, s => s.Part == BatteryPart.Left);

        var out_ = T0.AddMinutes(5);
        for (int sec = 0; sec <= 40; sec++) h.Observe(S(out_.AddSeconds(sec), 80, 80, lEar: false, rEar: true));
        var last = h.Last(BatteryPart.Left)!.Value;
        Assert.False(last.InEar);
        Assert.Equal(out_, last.At);
    }

    [Fact]
    public void Charging_counts_as_out_of_the_ear_and_is_recorded_at_once()
    {
        var h = new BatteryHistory();
        h.Observe(S(T0, 50, 50, lEar: true, rEar: true));
        h.Observe(S(T0.AddSeconds(5), 50, 50, lEar: true, rEar: true, lChg: true)); // Pro 3: "in ear" in the case
        var l = h.Last(BatteryPart.Left)!.Value;
        Assert.True(l.Charging);
        Assert.False(l.InEar);
        Assert.Equal(T0.AddSeconds(5), l.At);
    }

    [Fact]
    public void Keeps_a_week_and_a_hard_cap()
    {
        var h = new BatteryHistory();
        for (int m = 0; m <= 9 * 24 * 60; m += 10) h.Observe(S(T0.AddMinutes(m), 50 + m % 20, null));
        var newest = h.Samples[^1].At;
        Assert.All(h.Samples, s => Assert.True(newest - s.At <= BatteryHistory.Retention));
        Assert.True(h.Samples.Count <= BatteryHistory.MaxSamples);
    }

    [Fact]
    public void Other_AirPods_start_a_new_history()
    {
        var h = new BatteryHistory();
        h.Observe(S(T0, 80, 80));
        h.Observe(S(T0.AddMinutes(1), 30, 30, model: 0x3620));
        Assert.Equal((ushort)0x3620, h.ModelId);
        Assert.All(h.Samples, s => Assert.Equal(30, s.Percent));
    }

    [Fact]
    public void Survives_a_save_and_load()
    {
        var h = new BatteryHistory();
        h.Observe(S(T0, 80, 70, 60, lEar: true));
        h.Observe(S(T0.AddMinutes(3), 70, 70, 60, rChg: true));
        var back = BatteryHistory.FromJson(h.ToJson(), T0.AddHours(1), out var problem);
        Assert.Null(problem);
        Assert.Equal(h.ModelId, back.ModelId);
        Assert.Equal(h.Samples, back.Samples);
        Assert.Equal(70, back.Last(BatteryPart.Left)!.Value.Percent);
        Assert.Null(back.LastHeard(BatteryPart.Left)); // not heard since the restart
    }

    [Fact]
    public void Damaged_entries_cost_only_themselves()
    {
        long t = T0.ToUnixTimeSeconds();
        string json = $$"""
            {"v":1,"model":10016,"s":[[{{t}},0,80,2],[{{t}},9,80,0],[{{t}},1,"x",0],[{{t}},1,120,0],[{{t + 60}},1,70,1],[1,2],
             [{{t + 999_999}},0,10,0],[{{t - 8 * 86400}},0,90,0]]}
            """;
        var h = BatteryHistory.FromJson(json, T0.AddMinutes(5), out var problem);
        Assert.Equal(2, h.Samples.Count); // future and week-old entries dropped too
        Assert.Equal(new BatterySample(T0, BatteryPart.Left, 80, false, true), h.Samples[0]);
        Assert.Equal(new BatterySample(T0.AddMinutes(1), BatteryPart.Right, 70, true, false), h.Samples[1]);
        Assert.Contains("damaged", problem);
    }

    [Theory]
    [InlineData("{\"v\":1,\"s\":[[1764489600,0,80,0],[17644")]
    [InlineData("not json")]
    [InlineData("[1,2,3]")]
    [InlineData("{\"v\":99,\"s\":[]}")]
    public void Unreadable_files_give_an_empty_history(string json)
    {
        var h = BatteryHistory.FromJson(json, T0, out var problem);
        Assert.Empty(h.Samples);
        Assert.NotNull(problem);
        h.Observe(S(T0, 50, 50)); // and it still works
        Assert.Equal(2, h.Samples.Count);
    }

    [Fact]
    public void Exact_readings_from_the_advanced_session_are_kept_exactly()
    {
        var h = new BatteryHistory();
        h.Observe(BatteryPart.Left, 87, false, true, T0);
        h.Observe(BatteryPart.Left, 86, false, true, T0.AddMinutes(3));
        Assert.Equal([87, 86], h.Samples.Select(s => s.Percent));
    }
}

public class BatteryEstimatorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Min = TimeSpan.FromMinutes(1);

    private static void Near(double expectedMinutes, TimeSpan? actual, double tolerance = 20)
    {
        Assert.NotNull(actual);
        Assert.InRange(actual!.Value.TotalMinutes, expectedMinutes - tolerance, expectedMinutes + tolerance);
    }

    [Fact]
    public void Steady_drain_gives_the_time_to_empty()
    {
        // 30 min per 10 %: 5 h from full. After 2 h, about 3 h are left.
        var sim = new PodSim(T0).Charge(10 * Min, 5).Wear(TimeSpan.FromHours(2), 30, 30);
        var o = sim.Outlook();
        Assert.Equal(PodActivity.InUse, o.Left!.Activity);
        Assert.InRange(o.LeftDrain!.MinutesPer10, 28, 32);
        Near(sim.Left * 3, o.TimeLeft);
        Assert.False(o.Learning);
        Assert.Matches(@"^About (2 h 50 min|3 h|3 h 10 min) left$", o.Text);
    }

    [Fact]
    public void Works_with_levels_that_step_down_late_too()
    {
        // Same, if the advert only steps when the level has fully dropped below the shown value.
        var sim = new PodSim(T0) { Quantise = v => (int)(Math.Ceiling(v / 10 - 1e-9) * 10) };
        sim.Wear(TimeSpan.FromHours(2) + 10 * Min, 30, 30);
        Near(sim.Left * 3, sim.Outlook().TimeLeft);
    }

    [Fact]
    public void Each_pod_has_its_own_rate_and_the_lower_one_is_shown()
    {
        // The right pod carries the mic and drains faster.
        var sim = new PodSim(T0).Wear(TimeSpan.FromHours(2), leftMin10: 30, rightMin10: 20);
        var o = sim.Outlook();
        Assert.InRange(o.LeftDrain!.MinutesPer10, 28, 32);
        Assert.InRange(o.RightDrain!.MinutesPer10, 18.5, 21.5);
        Near(sim.Left * 3, o.Left!.TimeLeft);
        Near(sim.Right * 2, o.Right!.TimeLeft, 15);
        Assert.Equal(o.Right.TimeLeft, o.TimeLeft);
    }

    [Fact]
    public void One_pod_worn_uses_only_that_pod()
    {
        var sim = new PodSim(T0).Wear(TimeSpan.FromHours(2), 30, 30, right: false);
        var o = sim.Outlook();
        Assert.Equal(PodActivity.Idle, o.Right!.Activity);
        Assert.Null(o.Right.TimeLeft);
        Assert.Equal(o.Left!.TimeLeft, o.TimeLeft);
    }

    [Fact]
    public void Nothing_is_shown_until_two_steps_have_been_measured()
    {
        var sim = new PodSim(T0);
        sim.Wear(35 * Min, 30, 30); // the first step (to 90) only starts the clock
        Assert.Null(sim.Outlook().Text);
        Assert.True(sim.Outlook().Learning);

        sim.Wear(20 * Min, 30, 30); // to 80: one measured step (both pods at once count as one)
        Assert.Null(sim.Outlook().Text);
        Assert.Equal(1, sim.Outlook().LeftDrain!.Intervals);

        sim.Wear(30 * Min, 30, 30); // to 70: two measured steps
        Assert.NotNull(sim.Outlook().TimeLeft);
        Assert.Equal(2, sim.Outlook().LeftDrain!.Intervals);
    }

    [Fact]
    public void Charging_breaks_are_not_counted_as_use()
    {
        var sim = new PodSim(T0)
            .Wear(TimeSpan.FromHours(1.5), 30, 30)
            .Charge(20 * Min, 4)      // back in the case for a top-up (lid open)
            .Wear(TimeSpan.FromHours(1.5), 30, 30);
        var o = sim.Outlook();
        Assert.InRange(o.LeftDrain!.MinutesPer10, 28, 32);
        Near(sim.Left * 3, o.TimeLeft);
    }

    [Fact]
    public void Time_away_is_not_counted_as_use()
    {
        // Worn with the phone for two hours (not heard): 40 % gone. Across that gap nothing is measured.
        var sim = new PodSim(T0)
            .Wear(TimeSpan.FromHours(1.5), 30, 30)
            .Away(TimeSpan.FromHours(2), -40, -40)
            .Wear(TimeSpan.FromHours(1), 30, 30);
        var o = sim.Outlook();
        Assert.InRange(o.LeftDrain!.MinutesPer10, 28, 32);
        Near(sim.Left * 3, o.TimeLeft);
    }

    [Fact]
    public void Lying_on_the_desk_is_not_counted_as_use()
    {
        var sim = new PodSim(T0)
            .Wear(TimeSpan.FromHours(1.5), 30, 30)
            .Idle(TimeSpan.FromHours(3), 120)   // slow drain while out of the case
            .Wear(TimeSpan.FromHours(1), 30, 30);
        Assert.InRange(sim.Outlook().LeftDrain!.MinutesPer10, 28, 32);
    }

    [Fact]
    public void Short_breaks_out_of_the_ear_dont_throw_the_estimate()
    {
        var sim = new PodSim(T0).Wear(TimeSpan.FromHours(1), 30, 30).Idle(2 * Min, 1000).Wear(TimeSpan.FromHours(1), 30, 30);
        Near(sim.Left * 3, sim.Outlook().TimeLeft, 25);
    }

    [Fact]
    public void Recent_sessions_count_more_than_old_ones()
    {
        var sim = new PodSim(T0);
        for (int day = 0; day < 4; day++) // a week ago: 40 min per 10 %
        {
            sim.Left = sim.Right = 100;
            sim.Wear(TimeSpan.FromHours(3), 40, 40).Away(TimeSpan.FromHours(21), 0, 0);
        }
        sim.Away(TimeSpan.FromDays(2), 0, 0);
        sim.Left = sim.Right = 100;
        sim.Wear(TimeSpan.FromHours(2), 20, 20); // today, a call-heavy day: 20 min per 10 %
        double rate = sim.Outlook().LeftDrain!.MinutesPer10;
        Assert.InRange(rate, 20, 27);
    }

    [Fact]
    public void Exact_readings_estimate_too()
    {
        var sim = new PodSim(T0) { Quantise = v => (int)Math.Ceiling(v - 1e-9) };
        sim.Wear(TimeSpan.FromHours(1.5), 30, 30);
        Near(sim.Left * 3, sim.Outlook().TimeLeft, 5);
    }

    [Fact]
    public void Charging_in_the_case_says_when_it_will_be_full()
    {
        var sim = new PodSim(T0) { Left = 20, Right = 20 };
        sim.Charge(30 * Min, 5); // 5 min per 10 %
        var o = sim.Outlook();
        Assert.Equal(PodActivity.Charging, o.Left!.Activity);
        Assert.Null(o.TimeLeft);
        Assert.NotNull(o.ChargedIn);
        // 80 → 100: the slow top part hasn't been seen, so it's assumed slower than the rest.
        Assert.InRange(o.ChargedIn!.Value.TotalMinutes, 10, 45);
        Assert.StartsWith("Charged in about", o.Text);
    }

    [Fact]
    public void Nothing_is_said_about_AirPods_that_arent_heard_now()
    {
        var sim = new PodSim(T0).Wear(TimeSpan.FromHours(2), 30, 30);
        var later = BatteryEstimator.Estimate(sim.History, sim.Now.AddMinutes(5));
        Assert.Null(later.Left);
        Assert.Null(later.Text);
        Assert.False(later.Learning);
    }

    [Theory]
    [InlineData(4, "Less than 10 min left")]
    [InlineData(12, "About 10 min left")]
    [InlineData(33, "About 35 min left")]
    [InlineData(58, "About 1 h left")]
    [InlineData(127, "About 2 h 10 min left")]
    [InlineData(184, "About 3 h left")]
    [InlineData(331, "About 5 h 30 min left")]
    public void Time_left_is_rounded_like_a_person_would(int minutes, string expected) =>
        Assert.Equal(expected, BatteryEstimator.FormatTimeLeft(TimeSpan.FromMinutes(minutes)));

    [Theory]
    [InlineData(3, "Almost fully charged")]
    [InlineData(23, "Charged in about 25 min")]
    [InlineData(71, "Charged in about 1 h 10 min")]
    public void Charging_time_is_rounded_too(int minutes, string expected) =>
        Assert.Equal(expected, BatteryEstimator.FormatChargedIn(TimeSpan.FromMinutes(minutes)));
}

public class BatteryChartTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 18, 10, 0, TimeSpan.FromHours(1));
    private static string Clock(DateTimeOffset t) => t.ToString("HH:mm");

    [Fact]
    public void Gives_48_half_hour_bars_lined_up_with_the_clock()
    {
        var d = BatteryChart.Build(new BatteryHistory(), ChartSeries.AirPods, Now);
        Assert.Equal(48, d.Slots.Count);
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 18, 0, 0, Now.Offset), d.Slots[^1].Start);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 18, 30, 0, Now.Offset), d.From);
        Assert.False(d.HasAny);
        Assert.Equal(["00:00", "06:00", "12:00", "18:00"], d.Ticks(TimeSpan.FromHours(6)).Select(Clock));
        Assert.Equal("AirPods battery over the last 24 hours: no readings yet.", BatteryChart.Describe(d, Clock));
    }

    [Fact]
    public void Shows_the_lower_pod_charging_and_gaps()
    {
        var start = Now.AddHours(-6);
        var sim = new PodSim(start);
        sim.Wear(TimeSpan.FromHours(2), 30, 20)       // 12:10–14:10 worn
           .Away(TimeSpan.FromHours(1), 0, 0)         // 14:10–15:10 not heard
           .Charge(TimeSpan.FromHours(1), 6)          // 15:10–16:10 charging in the open case
           .Wear(TimeSpan.FromHours(2), 30, 30);      // 16:10–18:10 worn
        var d = BatteryChart.Build(sim.History, ChartSeries.AirPods, sim.Now);

        ChartSlot At(int h, int m) => d.Slots.Single(s => s.Start == new DateTimeOffset(2026, 11, 30, h, m, 0, Now.Offset));
        Assert.Null(At(11, 30).Percent);                // before the first reading
        Assert.Equal(sim.Quantise(100 - 10 * 50 / 20.0), At(12, 30).Percent); // right pod is lower: level at 13:00
        Assert.Null(At(14, 30).Percent);                // away
        Assert.True(At(15, 30).Charging);
        Assert.False(At(17, 0).Charging);
        Assert.NotNull(d.Slots[^1].Percent);

        var text = BatteryChart.Describe(d, Clock);
        Assert.StartsWith("AirPods battery over the last 24 hours: ", text);
        Assert.Contains("charging 15:00 to 16:00", text);   // 15:10–16:10, in whole bars
        Assert.Contains($"{At(17, 30).Percent} % at 18:00", text); // levels at 3-hour marks, when heard
        Assert.DoesNotContain("at 15:00", text);
        Assert.EndsWith($"Now {d.Slots[^1].Percent} %.", text);
    }

    [Fact]
    public void The_case_has_its_own_series()
    {
        var sim = new PodSim(Now.AddHours(-1)) { Case = 64 };
        sim.Charge(TimeSpan.FromMinutes(20), 5);
        var d = BatteryChart.Build(sim.History, ChartSeries.Case, sim.Now);
        Assert.Equal(60, d.Slots.Last(s => s.Percent is not null).Percent);
        Assert.StartsWith("Case battery", BatteryChart.Describe(d, Clock));
    }
}
