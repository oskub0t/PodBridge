using PodBridge.Core;
using PodBridge.Core.Ble;
using PodBridge.Core.Features;

namespace PodBridge.Core.Tests;

public class WalkAwayLockTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    // Field captures (AirPods Pro 3): worn, both in ear, pods out of the case (lid byte 0x13) ...
    private const string WornCapture = "071901272003888F130004B54EDA504A6ECDE3EB0C9C8DD037E473";
    // ... and both charging in the case (lid byte 0x34 = in case, open; 0x3C = closed).
    private const string InCaseCapture = "07190127201588B634000434AC5F4C95690298177BA4B46CA8DD1B";

    private static AirPodsStatus Advert(string hex, byte status, byte? lid, short rssi, DateTimeOffset at)
    {
        var bytes = Convert.FromHexString(hex);
        bytes[5] = status;
        if (lid is byte l) bytes[8] = l;
        return ProximityPairingParser.TryParse(bytes, rssi, at)!;
    }

    /// <summary>Both worn; the two pods take turns (0x2B from the left pod, 0x0B from the right).</summary>
    private static Func<DateTimeOffset, int, AirPodsStatus?> Wearing(short rssi = -50) =>
        (at, n) => Advert(WornCapture, n % 2 == 0 ? (byte)0x2B : (byte)0x0B, null, rssi, at);

    /// <summary>Both pods in the case, charging, lid open or closed.</summary>
    private static Func<DateTimeOffset, int, AirPodsStatus?> InCase(bool lidOpen, short rssi = -50) =>
        (at, n) => Advert(InCaseCapture, n % 2 == 0 ? (byte)0x75 : (byte)0x15, lidOpen ? (byte)0x34 : (byte)0x3C, rssi, at);

    private static readonly Func<DateTimeOffset, int, AirPodsStatus?> Silent = (_, _) => null;

    /// <summary>
    /// Drives the state machine like AppController does: your AirPods every 750 ms (worn cadence),
    /// other devices every 500 ms, and a check every second.
    /// </summary>
    private sealed class Sim
    {
        public readonly PodBridgeConfig Cfg = new() { MyModelId = 0x2720, WalkAwayLock = true, WalkAwayLockSeconds = 30 };
        public readonly WalkAwayLock Lock;
        public readonly List<string> Log = [];
        public readonly List<DateTimeOffset> Locks = [];
        public DateTimeOffset Now = T0;
        public DateTimeOffset LastInput = T0 - TimeSpan.FromHours(1);
        public bool Connected = true, Scanning = true, OtherDevices = true, InCall, Typing;
        private int _step, _advert;

        public Sim()
        {
            Lock = new WalkAwayLock(() => Cfg);
            Lock.Logged += (_, text) => Log.Add(text);
        }

        public Sim Run(double seconds, Func<DateTimeOffset, int, AirPodsStatus?> mine)
        {
            int steps = (int)(seconds * 4);
            for (int i = 0; i < steps; i++, _step++)
            {
                Now += TimeSpan.FromMilliseconds(250);
                if (_step % 3 == 0 && Scanning && mine(Now, _advert++) is AirPodsStatus s) Lock.ObserveMine(s);
                if (_step % 2 == 0 && Scanning && OtherDevices) Lock.ObserveAnyAdvert(Now);
                if (_step % 4 == 0) Check();
            }
            return this;
        }

        public bool Check()
        {
            if (Typing) LastInput = Now;
            Lock.ObserveScanning(Scanning, Now);
            Lock.ObserveConnection(Connected, Now);
            bool locked = Lock.Evaluate(Now, Now - LastInput, InCall);
            if (locked) Locks.Add(Now);
            return locked;
        }

        public bool Logged(string fragment) => Log.Any(l => l.Contains(fragment, StringComparison.Ordinal));
    }

    [Fact]
    public void Walking_away_wearing_them_locks_once_after_the_delay()
    {
        var sim = new Sim().Run(90, Wearing());
        Assert.True(sim.Logged("ARMED"));
        var lastNear = sim.Now;
        sim.Run(8, Wearing(-82)).Run(180, Silent); // fading out, then gone
        var at = Assert.Single(sim.Locks);
        Assert.InRange((at - lastNear).TotalSeconds, 30, 32);
        Assert.True(sim.Logged("LOCKING"));
        Assert.Contains("locked for this departure", sim.Lock.Describe(sim.Now));
    }

    [Fact]
    public void Signal_clearly_below_the_usual_level_counts_as_away()
    {
        // Still heard, but only far away (-80 dBm against a usual -50): you've left the desk.
        var sim = new Sim().Run(90, Wearing()).Run(60, Wearing(-80));
        Assert.Single(sim.Locks);
    }

    [Fact]
    public void Putting_them_in_the_case_and_closing_it_never_locks()
    {
        var sim = new Sim().Run(90, Wearing())
            .Run(5, InCase(lidOpen: true))
            .Run(4, InCase(lidOpen: false)) // they keep advertising ~4 s after the lid closes
            .Run(300, Silent);
        Assert.Empty(sim.Locks);
        Assert.True(sim.Logged("disarmed"));
        Assert.True(sim.Logged("no lock: last seen in the case, lid closed"));
        Assert.Single(sim.Log, l => l.Contains("no lock:")); // once per quiet period, not every second
    }

    [Fact]
    public void A_stall_right_after_their_last_advert_is_not_proof_of_scanning()
    {
        // Another device's advert 250 ms after your AirPods' last one, then Windows stops delivering.
        var sim = new Sim().Run(90, Wearing());
        sim.OtherDevices = false;
        sim.Lock.ObserveAnyAdvert(sim.Now + TimeSpan.FromMilliseconds(250));
        sim.Run(300, Silent);
        Assert.Empty(sim.Locks);
    }

    [Fact]
    public void Only_a_lid_closed_report_after_wearing_still_does_not_lock()
    {
        // Pods went in while scanning missed it; all we heard was one "lid closed" from the case.
        var sim = new Sim().Run(90, Wearing());
        sim.Lock.ObserveMine(Advert(InCaseCapture, 0x75, 0x3C, -50, sim.Now + TimeSpan.FromMilliseconds(100)));
        sim.Run(300, Silent);
        Assert.Empty(sim.Locks);
    }

    [Fact]
    public void Both_out_of_the_ears_on_the_desk_does_not_lock()
    {
        // 0x01/0x21: a pod out of the case, neither pod in an ear.
        var sim = new Sim().Run(90, Wearing())
            .Run(5, (at, n) => Advert(WornCapture, n % 2 == 0 ? (byte)0x21 : (byte)0x01, null, -50, at))
            .Run(300, Silent);
        Assert.Empty(sim.Locks);
        Assert.True(sim.Logged("out of your ears"));
    }

    [Fact]
    public void Scanning_stopped_is_not_walking_away()
    {
        var sim = new Sim().Run(90, Wearing());
        sim.Scanning = false;
        sim.Run(300, Silent);
        Assert.Empty(sim.Locks);

        // Back on, but it hears nothing at all: can't tell a stall from an empty room.
        sim.Scanning = true;
        sim.OtherDevices = false;
        sim.Run(120, Silent);
        Assert.Empty(sim.Locks);
        Assert.True(sim.Logged("scanning hasn't heard anything"));

        // Other devices show up again and your AirPods still don't: they really are gone.
        sim.OtherDevices = true;
        sim.Run(10, Silent);
        Assert.Single(sim.Locks);
    }

    [Fact]
    public void Scanning_restart_restarts_the_wait()
    {
        var sim = new Sim().Run(90, Wearing()).Run(25, Silent);
        sim.Scanning = false;
        sim.Run(2, Silent);
        sim.Scanning = true;
        var restarted = sim.Now;
        sim.Run(120, Silent);
        var at = Assert.Single(sim.Locks);
        Assert.True(at - restarted >= TimeSpan.FromSeconds(29)); // from the last check that saw it stopped
    }

    [Fact]
    public void Scanner_stall_with_nothing_heard_does_not_lock()
    {
        // Windows says it's scanning, but nothing at all is delivered (not even weak adverts).
        var sim = new Sim().Run(90, Wearing());
        sim.OtherDevices = false;
        sim.Run(600, Silent);
        Assert.Empty(sim.Locks);
    }

    [Fact]
    public void Using_the_PC_while_they_are_quiet_drops_this_departure()
    {
        var sim = new Sim().Run(90, Wearing());
        sim.Typing = true;
        sim.Run(60, Silent);
        sim.Typing = false;
        sim.Run(300, Silent); // even once the PC is idle again: someone is here
        Assert.Empty(sim.Locks);
        Assert.True(sim.Logged("this PC was used"));
        Assert.Contains("skipped", sim.Lock.Describe(sim.Now));

        // They come back, are worn a while, then you really leave: locks.
        sim.Run(90, Wearing()).Run(60, Silent);
        Assert.Single(sim.Locks);
    }

    [Fact]
    public void Input_before_they_went_quiet_does_not_block()
    {
        var sim = new Sim();
        sim.Typing = true;
        sim.Run(90, Wearing());
        sim.Typing = false; // stopped typing, got up, left
        sim.Run(60, Silent);
        Assert.Single(sim.Locks);
    }

    [Theory]
    [InlineData(10, 8)]
    [InlineData(30, 25)]
    [InlineData(60, 55)]
    public void Signal_gaps_shorter_than_the_delay_never_lock(int delay, double gap)
    {
        var sim = new Sim();
        sim.Cfg.WalkAwayLockSeconds = delay;
        sim.Run(90, Wearing());
        for (int i = 0; i < 6; i++) sim.Run(gap, Silent).Run(2, Wearing());
        Assert.Empty(sim.Locks);
    }

    [Fact]
    public void Coming_back_re_arms_only_after_being_worn_again()
    {
        var sim = new Sim().Run(90, Wearing()).Run(60, Silent);
        Assert.Single(sim.Locks);

        sim.Run(20, Wearing()).Run(60, Silent); // back for 20 s only: not armed again yet
        Assert.Single(sim.Locks);
        Assert.True(sim.Logged("worn only"));

        sim.Run(90, Wearing()).Run(60, Silent);
        Assert.Equal(2, sim.Locks.Count);
        Assert.True(sim.Logged("your AirPods are back"));
    }

    [Fact]
    public void Identical_pair_walking_past_does_not_arm()
    {
        var sim = new Sim().Run(15, Wearing(-60)).Run(120, Silent);
        Assert.Empty(sim.Locks);
    }

    [Fact]
    public void Not_connected_to_this_PC_does_not_lock()
    {
        // Worn but connected to the phone: could be anyone's identical pair, so never lock.
        var sim = new Sim { Connected = false };
        sim.Run(120, Wearing()).Run(120, Silent);
        Assert.Empty(sim.Locks);
        Assert.True(sim.Logged("not connected to this PC"));
    }

    [Fact]
    public void Connection_dropping_as_you_leave_still_locks()
    {
        var sim = new Sim().Run(90, Wearing());
        sim.Connected = false; // Bluetooth audio drops while walking off
        sim.Run(5, Wearing(-60)).Run(60, Silent);
        Assert.Single(sim.Locks);
    }

    [Fact]
    public void In_a_call_waits_and_locks_the_delay_after_the_call()
    {
        var sim = new Sim().Run(90, Wearing());
        sim.InCall = true;
        sim.Run(120, Silent);
        Assert.Empty(sim.Locks);
        Assert.True(sim.Logged("in a call → paused"));
        sim.InCall = false;
        var ended = sim.Now;
        sim.Run(60, Silent);
        var at = Assert.Single(sim.Locks);
        Assert.True(at - ended >= TimeSpan.FromSeconds(29));
    }

    [Fact]
    public void Adverts_thinned_out_by_a_long_call_do_not_lock_when_it_ends()
    {
        // Listen-only call, no input; hands-free audio starves BLE scanning so the worn AirPods go
        // unheard. When the call ends they're heard again within seconds: no lock.
        var sim = new Sim().Run(90, Wearing());
        sim.InCall = true;
        sim.Run(300, Silent);
        sim.InCall = false;
        sim.Run(3, Silent).Run(60, Wearing());
        Assert.Empty(sim.Locks);
    }

    [Fact]
    public void Waking_from_sleep_does_not_lock_at_once()
    {
        var sim = new Sim().Run(90, Wearing());
        sim.Now += TimeSpan.FromHours(2); // laptop slept; no checks meanwhile
        Assert.False(sim.Check());
        sim.Run(20, Silent);
        Assert.Empty(sim.Locks);
        Assert.True(sim.Logged("PC asleep"));
    }

    [Fact]
    public void Off_never_locks_and_turning_it_on_starts_a_fresh_wait()
    {
        var sim = new Sim();
        sim.Cfg.WalkAwayLock = false;
        sim.Run(90, Wearing()).Run(120, Silent);
        Assert.Empty(sim.Locks);
        Assert.Empty(sim.Log); // nothing logged while off
        Assert.Equal("off", sim.Lock.Describe(sim.Now));

        sim.Cfg.WalkAwayLock = true;
        var on = sim.Now;
        sim.Run(60, Silent);
        var at = Assert.Single(sim.Locks);
        Assert.True(at - on >= TimeSpan.FromSeconds(30));
        Assert.True(sim.Logged("walk-away lock on (30 s): ARMED"));
    }

    [Fact]
    public void A_weak_usual_signal_lowers_the_nearby_level_but_never_raises_it()
    {
        // Worn at a usual -62 dBm: "nearby" becomes -77, so -74 (head turned) is still here.
        var weak = new Sim().Run(90, Wearing(-62));
        Assert.Equal(-77, weak.Lock.NearRssi);
        weak.Run(120, Wearing(-74));
        Assert.Empty(weak.Locks);

        // Worn at -45: "nearby" stays at MinRssi (-70), not -60.
        var strong = new Sim().Run(90, Wearing(-45));
        Assert.Equal(-70, strong.Lock.NearRssi);
    }

    [Fact]
    public void One_pod_worn_with_the_other_in_the_open_case_on_the_desk_does_not_lock()
    {
        // The case pod keeps advertising strongly from the desk: they haven't all left. A missed
        // lock, by design (the open case is still here).
        var sim = new Sim().Run(90, (at, n) => n % 2 == 0
            ? Advert(WornCapture, 0x2B, null, -50, at)
            : Advert(InCaseCapture, 0x75, 0x34, -50, at));
        sim.Run(120, (at, n) => n % 2 == 0 ? null : Advert(InCaseCapture, 0x75, 0x34, -50, at));
        Assert.Empty(sim.Locks);
    }

    [Fact]
    public void One_pod_worn_and_walking_away_locks()
    {
        // Left pod worn (0x33 from the left, out of the case; right charging in a case elsewhere).
        static AirPodsStatus LeftWorn(DateTimeOffset at)
        {
            var bytes = Convert.FromHexString("07190127203388A61700057B41C7247934D8D25E1EA2C15436B297");
            return ProximityPairingParser.TryParse(bytes, -50, at)!;
        }
        Assert.Equal(1, LeftWorn(T0).InEarCount);
        var sim = new Sim().Run(90, (at, _) => LeftWorn(at)).Run(60, Silent);
        Assert.Single(sim.Locks);
    }

    [Fact]
    public void Describe_explains_the_state()
    {
        var sim = new Sim().Run(30, Wearing());
        Assert.Contains("not armed (worn only", sim.Lock.Describe(sim.Now));
        sim.Run(40, Wearing());
        var text = sim.Lock.Describe(sim.Now);
        Assert.Contains("ARMED", text);
        Assert.Contains("on, after 30 s", text);
        Assert.Contains("usual worn -50 dBm", text);
    }

    [Fact]
    public void Delay_is_clamped()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), WalkAwayLock.DelayFor(new PodBridgeConfig { WalkAwayLockSeconds = 0 }));
        Assert.Equal(TimeSpan.FromSeconds(30), WalkAwayLock.DelayFor(new PodBridgeConfig()));
        Assert.False(new PodBridgeConfig().WalkAwayLock); // opt-in
    }
}
