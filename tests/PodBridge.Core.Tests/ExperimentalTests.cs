using PodBridge.Core.Ble;
using PodBridge.Core.Features;

namespace PodBridge.Core.Tests;

public class PresentationClickerTests
{
    [Theory]
    [InlineData(MediaCommand.PlayPause, SlideAction.NextSlide)]   // one press
    [InlineData(MediaCommand.Play, SlideAction.NextSlide)]        // AVRCP can send play / pause separately
    [InlineData(MediaCommand.Pause, SlideAction.NextSlide)]
    [InlineData(MediaCommand.Next, SlideAction.NextSlide)]        // two presses
    [InlineData(MediaCommand.Previous, SlideAction.PreviousSlide)] // three presses
    [InlineData(MediaCommand.Stop, SlideAction.None)]
    public void Press_to_slide_action(MediaCommand command, SlideAction expected) =>
        Assert.Equal(expected, PresentationClicker.ActionFor(command));

    [Fact]
    public void Slide_actions_send_arrow_keys()
    {
        Assert.Equal(0x27, PresentationClicker.KeyFor(SlideAction.NextSlide));     // VK_RIGHT
        Assert.Equal(0x25, PresentationClicker.KeyFor(SlideAction.PreviousSlide)); // VK_LEFT
        Assert.Equal(0, PresentationClicker.KeyFor(SlideAction.None));
    }

    [Theory]
    [InlineData(0xB3, MediaCommand.PlayPause)]
    [InlineData(0xB0, MediaCommand.Next)]
    [InlineData(0xB1, MediaCommand.Previous)]
    [InlineData(0xB2, MediaCommand.Stop)]
    public void Media_virtual_keys(int vk, MediaCommand expected) =>
        Assert.Equal(expected, PresentationClicker.FromVirtualKey(vk));

    [Theory]
    [InlineData(0x27)] // right arrow (what we send ourselves)
    [InlineData(0xAF)] // volume up: not a stem press
    [InlineData(0x41)] // 'A'
    public void Other_keys_are_not_media_commands(int vk) => Assert.Null(PresentationClicker.FromVirtualKey(vk));

    [Theory]
    [InlineData(14, MediaCommand.PlayPause)]
    [InlineData(46, MediaCommand.Play)]
    [InlineData(47, MediaCommand.Pause)]
    [InlineData(11, MediaCommand.Next)]
    [InlineData(12, MediaCommand.Previous)]
    [InlineData(13, MediaCommand.Stop)]
    public void App_commands(int cmd, MediaCommand expected) => Assert.Equal(expected, PresentationClicker.FromAppCommand(cmd));

    [Theory]
    [InlineData(8)]  // volume mute
    [InlineData(10)] // volume up
    [InlineData(1)]  // browser back
    public void Other_app_commands_are_ignored(int cmd) => Assert.Null(PresentationClicker.FromAppCommand(cmd));

    [Theory]
    [InlineData("screenClass", "POWERPNT", true, true)]       // slide show
    [InlineData("screenClass", "POWERPNT.EXE", false, true)]  // slide show in a window ("browsed by an individual")
    [InlineData("PodiumParent", "powerpnt", false, true)]     // presenter view
    [InlineData("PPTFrameClass", "POWERPNT", false, false)]   // the editor
    [InlineData("PPTFrameClass", "POWERPNT", true, false)]    // editor maximised over the taskbar is still the editor
    [InlineData("screenClass", "notepad", true, false)]       // same class name, other app
    [InlineData("SALFRAME", "soffice.bin", true, true)]       // LibreOffice Impress presenting
    [InlineData("SALFRAME", "soffice.bin", false, false)]     // LibreOffice editor
    [InlineData("Chrome_WidgetWin_1", "chrome", true, false)] // full-screen video: keep play/pause
    [InlineData("MediaPlayerClassicW", "mpc-hc64", true, false)]
    [InlineData(null, null, false, false)]
    public void Slide_show_in_front(string? cls, string? process, bool fullScreen, bool expected) =>
        Assert.Equal(expected, PresentationClicker.IsSlideShow(new ForegroundInfo(cls, process, fullScreen)));

    [Fact]
    public void No_foreground_window_is_not_a_slide_show() => Assert.False(PresentationClicker.IsSlideShow(null));

    [Fact]
    public void Describe_names_the_slide_show()
    {
        Assert.Equal("PowerPoint slide show", PresentationClicker.Describe(new("screenClass", "POWERPNT", true)));
        Assert.Equal("PowerPoint presenter view", PresentationClicker.Describe(new("PodiumParent", "POWERPNT", false)));
        Assert.Equal("chrome (Chrome_WidgetWin_1, full screen)", PresentationClicker.Describe(new("Chrome_WidgetWin_1", "chrome", true)));
    }

    [Fact]
    public void Echo_on_the_other_channel_is_dropped()
    {
        var d = new PressDeduplicator();
        var t = DateTimeOffset.UnixEpoch;
        Assert.True(d.IsNew(MediaCommand.PlayPause, PressChannel.MediaKey, t));
        Assert.False(d.IsNew(MediaCommand.PlayPause, PressChannel.AppCommand, t.AddMilliseconds(30)));
        // Play/pause may come back as plain "play" through the other path.
        Assert.True(d.IsNew(MediaCommand.Next, PressChannel.MediaKey, t.AddSeconds(2)));
        Assert.False(d.IsNew(MediaCommand.Next, PressChannel.AppCommand, t.AddSeconds(2.1)));
    }

    [Fact]
    public void Play_and_play_pause_count_as_the_same_press_across_channels()
    {
        var d = new PressDeduplicator();
        var t = DateTimeOffset.UnixEpoch;
        Assert.True(d.IsNew(MediaCommand.PlayPause, PressChannel.MediaKey, t));
        Assert.False(d.IsNew(MediaCommand.Play, PressChannel.AppCommand, t.AddMilliseconds(50)));
    }

    [Fact]
    public void Same_channel_presses_always_count()
    {
        var d = new PressDeduplicator();
        var t = DateTimeOffset.UnixEpoch;
        Assert.True(d.IsNew(MediaCommand.Next, PressChannel.MediaKey, t));
        Assert.True(d.IsNew(MediaCommand.Next, PressChannel.MediaKey, t.AddMilliseconds(100)));
    }

    [Fact]
    public void Different_command_or_late_echo_counts()
    {
        var d = new PressDeduplicator();
        var t = DateTimeOffset.UnixEpoch;
        Assert.True(d.IsNew(MediaCommand.Next, PressChannel.MediaKey, t));
        Assert.True(d.IsNew(MediaCommand.Previous, PressChannel.AppCommand, t.AddMilliseconds(50)));
        Assert.True(d.IsNew(MediaCommand.Previous, PressChannel.MediaKey, t.AddSeconds(1)));
    }
}

public class StemPressTestTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UnixEpoch;

    [Fact]
    public void Nothing_before_a_test()
    {
        var t = new StemPressTest();
        Assert.False(t.HasResult);
        Assert.Equal("", t.Status(T0));
        t.Observe(MediaCommand.Next, PressChannel.MediaKey, T0); // not listening: ignored
        Assert.False(t.IsRunning(T0));
    }

    [Fact]
    public void Listening_then_nothing_received()
    {
        var t = new StemPressTest();
        t.Start(T0);
        Assert.True(t.IsRunning(T0.AddSeconds(5)));
        Assert.Contains("25 s left", t.Status(T0.AddSeconds(5)));
        var end = T0 + StemPressTest.Duration;
        Assert.True(t.CheckFinished(end));
        Assert.False(t.CheckFinished(end.AddSeconds(1))); // reported once
        Assert.StartsWith("Nothing reached PodBridge", t.Status(end));
    }

    [Fact]
    public void One_press_on_both_channels_is_one_press()
    {
        var t = new StemPressTest();
        t.Start(T0);
        t.Observe(MediaCommand.PlayPause, PressChannel.MediaKey, T0.AddSeconds(3));
        t.Observe(MediaCommand.PlayPause, PressChannel.AppCommand, T0.AddSeconds(3.05));
        Assert.Equal("Last press: play/pause, received as a media key and an app command. 1 press so far.",
            t.Status(T0.AddSeconds(4)));
    }

    [Fact]
    public void Several_presses_summarised_at_the_end()
    {
        var t = new StemPressTest();
        t.Start(T0);
        t.Observe(MediaCommand.PlayPause, PressChannel.AppCommand, T0.AddSeconds(2));
        t.Observe(MediaCommand.Next, PressChannel.AppCommand, T0.AddSeconds(6));
        t.Observe(MediaCommand.Previous, PressChannel.AppCommand, T0.AddSeconds(9));
        var end = T0 + StemPressTest.Duration;
        Assert.Equal("Done: 3 presses, received as an app command. Last press: previous track, received as an app command.",
            t.Status(end));
    }

    [Fact]
    public void Presses_after_the_end_are_ignored_and_restart_clears()
    {
        var t = new StemPressTest();
        t.Start(T0);
        var end = T0 + StemPressTest.Duration;
        t.Observe(MediaCommand.Next, PressChannel.MediaKey, end.AddSeconds(1));
        Assert.StartsWith("Nothing reached", t.Status(end.AddSeconds(1)));
        t.Start(end.AddSeconds(2));
        t.Observe(MediaCommand.Next, PressChannel.MediaKey, end.AddSeconds(3));
        Assert.Contains("next track, received as a media key", t.Status(end.AddSeconds(3)));
    }
}

public class PodFinderTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UnixEpoch;

    /// <summary>A real AirPods Pro 3 advert with the status byte and signal patched.</summary>
    private static AirPodsStatus Advert(bool fromLeft, short rssi, double seconds)
    {
        var bytes = Convert.FromHexString("07190127203388A61700057B41C7247934D8D25E1EA2C15436B297");
        bytes[5] = fromLeft ? (byte)0x33 : (byte)0x13; // 0x20 set = the left pod is advertising
        return ProximityPairingParser.TryParse(bytes, rssi, T0.AddSeconds(seconds))!;
    }

    [Theory]
    [InlineData(-90, 0)]
    [InlineData(-100, 0)]
    [InlineData(-40, 1)]
    [InlineData(-30, 1)]
    [InlineData(-65, 0.5)]
    public void Closeness_from_floor_to_ceiling(double rssi, double expected) =>
        Assert.Equal(expected, PodFinder.Closeness(rssi), 3);

    [Fact]
    public void Status_bit_0x20_says_which_pod_advertised()
    {
        Assert.Equal(Pod.Left, PodFinder.AdvertisingPod(Advert(true, -50, 0)));
        Assert.Equal(Pod.Right, PodFinder.AdvertisingPod(Advert(false, -50, 0)));
    }

    [Fact]
    public void Never_heard()
    {
        var f = new PodFinder();
        var r = f.Read(Pod.Left, T0);
        Assert.False(r.Heard);
        Assert.Null(r.SinceLast);
        Assert.Equal(0, r.Closeness);
    }

    [Fact]
    public void Alternating_pods_are_tracked_separately()
    {
        // The left pod lies next to the PC, the right one across the room; adverts alternate.
        var f = new PodFinder();
        for (int i = 0; i < 20; i++)
        {
            f.Observe(Advert(true, -45, i * 0.3));
            f.Observe(Advert(false, -85, i * 0.3 + 0.15));
        }
        var now = T0.AddSeconds(6);
        var left = f.Read(Pod.Left, now);
        var right = f.Read(Pod.Right, now);
        Assert.True(left.Heard && right.Heard);
        Assert.Equal(-45, left.Rssi!.Value, 1);
        Assert.Equal(-85, right.Rssi!.Value, 1);
        Assert.Equal(Proximity.VeryClose, left.Proximity);
        Assert.Equal(Proximity.Far, right.Proximity);
    }

    [Fact]
    public void Placeholder_signal_is_ignored()
    {
        var f = new PodFinder();
        Assert.Null(f.Observe(Advert(true, -127, 0))); // Windows' "no reading"
        Assert.Null(f.Observe(Advert(true, 0, 0)));
        Assert.False(f.Read(Pod.Left, T0).Heard);
    }

    [Fact]
    public void A_single_outlier_barely_moves_the_meter()
    {
        var f = new PodFinder();
        for (int i = 0; i < 10; i++) f.Observe(Advert(true, -60, i * 0.3));
        f.Observe(Advert(true, -100, 3.0));   // one bad reading (a hand over the antenna, a reflection)
        var r = f.Read(Pod.Left, T0.AddSeconds(3));
        Assert.Equal(-60, r.Rssi!.Value, 1);
        Assert.Equal(Proximity.Close, r.Proximity);
    }

    [Fact]
    public void Moving_closer_reads_warmer_then_settles()
    {
        var f = new PodFinder();
        double t = 0;
        for (; t < 6; t += 0.3) f.Observe(Advert(false, -85, t));
        Assert.Equal(Warmth.Steady, f.Read(Pod.Right, T0.AddSeconds(t)).Trend);
        for (double end = t + 2; t < end; t += 0.3) f.Observe(Advert(false, -60, t));
        var warmer = f.Read(Pod.Right, T0.AddSeconds(t));
        Assert.Equal(Warmth.Warmer, warmer.Trend);
        Assert.True(warmer.Rssi > -75);
        for (double end = t + 30; t < end; t += 0.3) f.Observe(Advert(false, -60, t));
        Assert.Equal(Warmth.Steady, f.Read(Pod.Right, T0.AddSeconds(t)).Trend);
    }

    [Fact]
    public void Moving_away_reads_colder()
    {
        var f = new PodFinder();
        double t = 0;
        for (; t < 6; t += 0.3) f.Observe(Advert(true, -50, t));
        for (double end = t + 2; t < end; t += 0.3) f.Observe(Advert(true, -75, t));
        Assert.Equal(Warmth.Colder, f.Read(Pod.Left, T0.AddSeconds(t)).Trend);
    }

    [Fact]
    public void Not_heard_after_a_few_seconds()
    {
        var f = new PodFinder();
        f.Observe(Advert(true, -55, 0));
        Assert.True(f.Read(Pod.Left, T0.AddSeconds(3)).Heard);
        var r = f.Read(Pod.Left, T0.AddSeconds(10));
        Assert.False(r.Heard);
        Assert.Equal(0, r.Closeness);
        Assert.Equal(TimeSpan.FromSeconds(10), r.SinceLast);
        Assert.False(f.Read(Pod.Right, T0.AddSeconds(3)).Heard); // the other pod never spoke
    }

    [Fact]
    public void After_a_gap_the_meter_starts_from_the_new_reading()
    {
        // Pod went quiet (case closed, or out of range) and then is heard from somewhere else.
        var f = new PodFinder();
        for (int i = 0; i < 10; i++) f.Observe(Advert(true, -88, i * 0.3));
        f.Observe(Advert(true, -48, 20));
        var r = f.Read(Pod.Left, T0.AddSeconds(20));
        Assert.True(r.Heard);
        Assert.Equal(-48, r.Rssi!.Value, 1);
        Assert.Equal(Warmth.Steady, r.Trend); // no history yet
    }

    [Fact]
    public void Out_of_order_reading_is_ignored()
    {
        var f = new PodFinder();
        f.Observe(Advert(true, -60, 2));
        f.Observe(Advert(true, -90, 1));
        Assert.Equal(-60, f.Read(Pod.Left, T0.AddSeconds(2)).Rssi!.Value, 1);
    }

    [Fact]
    public void Reset_forgets_both_pods()
    {
        var f = new PodFinder();
        f.Observe(Advert(true, -60, 0));
        f.Observe(Advert(false, -60, 0.1));
        f.Reset();
        Assert.False(f.Read(Pod.Left, T0.AddSeconds(0.2)).Heard);
        Assert.False(f.Read(Pod.Right, T0.AddSeconds(0.2)).Heard);
    }

    [Theory]
    [InlineData(0.31, Proximity.Far, Proximity.Far)]         // just over the edge: stay
    [InlineData(0.34, Proximity.Far, Proximity.Nearby)]      // clearly over: move
    [InlineData(0.28, Proximity.Nearby, Proximity.Nearby)]
    [InlineData(0.20, Proximity.Nearby, Proximity.Far)]
    [InlineData(0.90, Proximity.Far, Proximity.VeryClose)]   // big jump
    [InlineData(0.60, null, Proximity.Close)]
    public void Proximity_bands_have_hysteresis(double closeness, Proximity? previous, Proximity expected) =>
        Assert.Equal(expected, PodSignal.BandFor(closeness, previous));
}
