using PodBridge.Core.Audio;

namespace PodBridge.Core.Tests;

public class MicRepairTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 15, 17, 30, TimeSpan.Zero);

    /// <summary>Runs one tick and returns the command.</summary>
    private static MicRepairCommand Tick(MicRepair r, bool connected, bool hasMic, string? busy, double seconds) =>
        r.Tick(connected, hasMic, busy, T0.AddSeconds(seconds)).Command;

    [Fact]
    public void Full_cycle_waits_for_a_quiet_moment_then_disconnects_and_reconnects()
    {
        // 0.4.10/0.4.11 field logs: connected, stereo only, Headset endpoints "not present";
        // a disconnect → connect brought the mic back (owner).
        var r = new MicRepair();
        Assert.StartsWith("mic repair: will reconnect", r.Request());
        Assert.Equal(MicRepairState.WaitingForSafeMoment, r.State);
        Assert.True(r.Pending);

        Assert.Equal(MicRepairCommand.None, Tick(r, true, false, null, 0));
        Assert.Equal(MicRepairCommand.None, Tick(r, true, false, null, 2));   // quiet, but not long enough
        Assert.Equal(MicRepairCommand.Disconnect, Tick(r, true, false, null, 3));
        Assert.Equal(MicRepairState.Disconnecting, r.State);
        Assert.True(r.Busy);

        Assert.Equal(MicRepairCommand.None, Tick(r, true, false, null, 4));
        Assert.Equal(MicRepairCommand.Connect, Tick(r, false, false, null, 5));
        Assert.Equal(MicRepairState.Reconnecting, r.State);

        Assert.Equal(MicRepairCommand.None, Tick(r, true, false, null, 9));  // stereo first
        var done = r.Tick(true, true, null, T0.AddSeconds(11));               // mic a moment later
        Assert.Equal(MicRepairState.Done, r.State);
        Assert.Equal(MicRepairOutcome.MicBack, r.Outcome);
        Assert.Contains("mic is back", done.Note);
        Assert.False(r.Busy);
    }

    [Fact]
    public void Defers_while_in_a_call_or_playing_and_logs_each_reason_once()
    {
        var r = new MicRepair();
        r.Request();
        var first = r.Tick(true, false, "in a call", T0);
        Assert.Equal("mic repair waiting: in a call", first.Note);
        Assert.Null(r.Tick(true, false, "in a call", T0.AddMinutes(10)).Note);
        Assert.Equal(MicRepairCommand.None, Tick(r, true, false, "audio is playing", 1200));
        Assert.Equal(MicRepairCommand.None, Tick(r, true, false, null, 1201));
        Assert.Equal(MicRepairCommand.None, Tick(r, true, false, "audio is playing", 1203)); // quiet clock restarts
        Assert.Equal(MicRepairCommand.None, Tick(r, true, false, null, 1204));
        Assert.Equal(MicRepairCommand.None, Tick(r, true, false, null, 1206));
        Assert.Equal(MicRepairCommand.Disconnect, Tick(r, true, false, null, 1207));
    }

    [Fact]
    public void Refused_disconnect_stops_and_does_not_retry_this_connection()
    {
        var r = new MicRepair();
        r.Request();
        Tick(r, true, false, null, 0);
        Assert.Equal(MicRepairCommand.Disconnect, Tick(r, true, false, null, 3));
        Assert.Contains("refused", r.Refused(MicRepairCommand.Disconnect));
        Assert.Equal(MicRepairState.Failed, r.State);
        Assert.Equal(MicRepairOutcome.DisconnectRefused, r.Outcome);

        Assert.StartsWith("mic repair not started", r.Request());
        Assert.Equal(MicRepairCommand.None, Tick(r, true, false, null, 60));

        // The user disconnects and connects again later: a new connection may be repaired.
        Tick(r, false, false, null, 120);
        Assert.Equal(MicRepairState.Idle, r.State);
        Assert.StartsWith("mic repair: will reconnect", r.Request());
    }

    [Fact]
    public void Once_per_connection_our_own_disconnect_does_not_rearm_it()
    {
        var r = new MicRepair();
        r.Request();
        Tick(r, true, false, null, 0);
        Tick(r, true, false, null, 3);           // disconnect
        Tick(r, false, false, null, 4);          // gone → connect
        Tick(r, true, false, null, 6);           // back, still no mic
        Assert.Equal(MicRepairCommand.None, Tick(r, true, false, null, 15));
        Assert.Equal(MicRepairState.Reconnecting, r.State); // MicHeal may still bring the hands-free link up
        Assert.Equal(MicRepairCommand.None, Tick(r, true, false, null, 21));
        Assert.Equal(MicRepairState.Failed, r.State);
        Assert.Equal(MicRepairOutcome.StillNoMic, r.Outcome);

        // MicHeal asks again on the reconnected link: refused, no endless loop.
        Assert.StartsWith("mic repair not started", r.Request());
        Assert.Equal(MicRepairState.Failed, r.State);
    }

    [Fact]
    public void Connects_anyway_if_windows_never_reports_the_disconnect()
    {
        var r = new MicRepair();
        r.Request();
        Tick(r, true, false, null, 0);
        Tick(r, true, false, null, 3);
        Assert.Equal(MicRepairCommand.None, Tick(r, true, false, null, 10));
        var step = r.Tick(true, false, null, T0.AddSeconds(11)); // 8 s after the request
        Assert.Equal(MicRepairCommand.Connect, step.Command);
        Assert.Contains("connect anyway", step.Note);
    }

    [Fact]
    public void Retries_connect_once_then_gives_up()
    {
        var r = new MicRepair();
        r.Request();
        Tick(r, true, false, null, 0);
        Tick(r, true, false, null, 3);
        Assert.Equal(MicRepairCommand.Connect, Tick(r, false, false, null, 4));
        Assert.Equal(MicRepairCommand.None, Tick(r, false, false, null, 10));
        Assert.Equal(MicRepairCommand.Connect, Tick(r, false, false, null, 12));  // one retry
        Assert.Equal(MicRepairCommand.None, Tick(r, false, false, null, 18));
        Assert.Equal(MicRepairCommand.None, Tick(r, false, false, null, 24));
        Assert.Equal(MicRepairState.Failed, r.State);
        Assert.Equal(MicRepairOutcome.DidNotReconnect, r.Outcome);
    }

    [Fact]
    public void Refused_connect_fails()
    {
        var r = new MicRepair();
        r.Request();
        Tick(r, true, false, null, 0);
        Tick(r, true, false, null, 3);
        Tick(r, false, false, null, 4);
        r.Refused(MicRepairCommand.Connect);
        Assert.Equal(MicRepairOutcome.ConnectRefused, r.Outcome);
    }

    [Fact]
    public void Nothing_to_do_if_the_mic_turns_up_while_waiting()
    {
        var r = new MicRepair();
        r.Request();
        Tick(r, true, false, "in a call", 0);
        Assert.Equal(MicRepairCommand.None, Tick(r, true, true, null, 5));
        Assert.Equal(MicRepairOutcome.MicCameBackByItself, r.Outcome);
    }

    [Fact]
    public void Disconnect_while_waiting_cancels_and_rearms()
    {
        var r = new MicRepair();
        r.Request();
        Assert.NotNull(r.Tick(false, false, null, T0).Note);
        Assert.Equal(MicRepairState.Idle, r.State);
    }

    [Fact]
    public void Does_nothing_until_asked()
    {
        var r = new MicRepair();
        Assert.Equal(MicRepairCommand.None, Tick(r, true, false, null, 0));
        Assert.Equal(MicRepairCommand.None, Tick(r, true, false, null, 100));
        Assert.Equal(MicRepairState.Idle, r.State);
    }
}

public class QualityGuardTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
    private static readonly List<string> CallApps = new PodBridgeConfig().CallApps;

    private static readonly MicHolder Edge = new(4242, "Microsoft Edge",
        @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe");
    private static readonly MicHolder NewTeams = new(5150, "Microsoft Teams",
        @"C:\Program Files\WindowsApps\MSTeams_25031.805.3440.5290_x64__8wekyb3d8bbwe\ms-teams.exe");
    private static readonly MicHolder ClassicTeams = new(5151, "Microsoft Teams (work or school)",
        @"C:\Users\sam\AppData\Local\Microsoft\Teams\current\Teams.exe");

    [Fact]
    public void Warns_once_per_app_per_hour()
    {
        var g = new QualityGuard();
        var u = g.Observe([Edge], inCall: false, CallApps, T0);
        Assert.Equal([Edge], u.Opened);
        Assert.Equal([Edge], u.Warn);

        Assert.Empty(g.Observe([Edge], false, CallApps, T0.AddSeconds(3)).Warn);          // still holding
        Assert.Equal(["Microsoft Edge"], g.Observe([], false, CallApps, T0.AddMinutes(1)).Closed);
        Assert.Empty(g.Observe([Edge], false, CallApps, T0.AddMinutes(30)).Warn);          // within the hour
        g.Observe([], false, CallApps, T0.AddMinutes(31));
        Assert.Equal([Edge], g.Observe([Edge], false, CallApps, T0.AddMinutes(61)).Warn);
    }

    [Fact]
    public void A_long_hold_is_not_repeated_every_hour()
    {
        var g = new QualityGuard();
        g.Observe([Edge], false, CallApps, T0);
        Assert.Empty(g.Observe([Edge], false, CallApps, T0.AddHours(3)).Warn);
    }

    [Fact]
    public void Never_for_call_apps()
    {
        var g = new QualityGuard();
        Assert.Empty(g.Observe([NewTeams, ClassicTeams], false, CallApps, T0).Warn);
        Assert.True(QualityGuard.IsCallApp(NewTeams, CallApps));    // "MSTeams" in the package path
        Assert.True(QualityGuard.IsCallApp(ClassicTeams, CallApps)); // "Teams.exe"
        Assert.False(QualityGuard.IsCallApp(Edge, CallApps));
    }

    [Fact]
    public void Not_during_a_call_but_after_it_if_the_app_still_holds_the_mic()
    {
        var g = new QualityGuard();
        Assert.Empty(g.Observe([Edge], inCall: true, CallApps, T0).Warn);
        Assert.Equal([Edge], g.Observe([Edge], inCall: false, CallApps, T0.AddMinutes(20)).Warn);
    }

    [Fact]
    public void Tracks_current_users()
    {
        var g = new QualityGuard();
        g.Observe([Edge, NewTeams], false, CallApps, T0);
        Assert.Equal(2, g.Current.Count);
        var u = g.Observe([NewTeams], false, CallApps, T0.AddSeconds(3));
        Assert.Empty(u.Opened);
        Assert.Equal(["Microsoft Edge"], u.Closed);
        Assert.Single(g.Current);
    }
}
