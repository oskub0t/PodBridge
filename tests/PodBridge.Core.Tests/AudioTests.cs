using PodBridge.Core.Audio;

namespace PodBridge.Core.Tests;

public class FakeBackend : IAudioBackend
{
    public List<AudioEndpoint> Endpoints { get; } = [];
    public Dictionary<(Flow, Role), string> Defaults { get; } = [];

    public IReadOnlyList<AudioEndpoint> GetEndpoints() => Endpoints;
    public string? GetDefaultId(Flow flow, Role role) => Defaults.GetValueOrDefault((flow, role));
    public void SetDefault(string id, Role role)
    {
        var e = Endpoints.Single(x => x.Id == id);
        Defaults[(e.Flow, role)] = id;
    }
}

public class EndpointResolverTests
{
    [Theory]
    [InlineData("Headphones (AirPods Pro)", "AirPods Pro")]
    [InlineData("Headset (AirPods Pro Hands-Free AG Audio)", "AirPods Pro")]
    [InlineData("Headset (Sam’s AirPods Pro Hands-Free)", "Sam’s AirPods Pro")]
    [InlineData("Headphones (AirPods Pro Stereo)", "AirPods Pro")]
    [InlineData("Microphone (Realtek(R) Audio)", "Realtek(R) Audio")]
    public void Extracts_device_name(string endpoint, string expected) =>
        Assert.Equal(expected, EndpointResolver.BaseDeviceName(endpoint));

    [Fact]
    public void Win10_style_two_outputs_and_mic()
    {
        var eps = new List<AudioEndpoint>
        {
            new("spk", "Speakers (Realtek(R) Audio)", Flow.Render, true),
            new("a2dp", "Headphones (AirPods Pro)", Flow.Render, true),
            new("hfp", "Headset (AirPods Pro Hands-Free AG Audio)", Flow.Render, true),
            new("mic", "Headset (AirPods Pro Hands-Free AG Audio)", Flow.Capture, true),
            new("lapmic", "Microphone Array (Realtek(R) Audio)", Flow.Capture, true),
            new("other", "Headphones (AirPods 4)", Flow.Render, false), // colleague once paired here
        };
        var r = EndpointResolver.Resolve(eps, new PodBridgeConfig { DeviceName = "AirPods Pro" })!;
        Assert.Equal("a2dp", r.MusicOutput!.Id);
        Assert.Equal("hfp", r.CallOutput!.Id);
        Assert.Equal("mic", r.Mic!.Id);
    }

    [Fact]
    public void Unified_endpoint_has_no_separate_call_output()
    {
        var eps = new List<AudioEndpoint>
        {
            new("one", "Headphones (AirPods Pro)", Flow.Render, true),
            new("mic", "Headset (AirPods Pro)", Flow.Capture, true),
        };
        var r = EndpointResolver.Resolve(eps, new PodBridgeConfig())!;
        Assert.Equal("AirPods Pro", r.DeviceName);
        Assert.Equal("one", r.MusicOutput!.Id);
        Assert.Null(r.CallOutput);
        Assert.Equal("one", r.CallOutputOrMusic!.Id);
    }

    [Fact]
    public void No_airpods_returns_null() =>
        Assert.Null(EndpointResolver.Resolve(
            [new AudioEndpoint("spk", "Speakers (Realtek(R) Audio)", Flow.Render, true)],
            new PodBridgeConfig()));
}

public class AudioModeControllerTests
{
    private static FakeBackend Connected()
    {
        var b = new FakeBackend();
        b.Endpoints.AddRange([
            new("spk", "Speakers (Realtek(R) Audio)", Flow.Render, true),
            new("a2dp", "Headphones (AirPods Pro)", Flow.Render, true),
            new("hfp", "Headset (AirPods Pro Hands-Free AG Audio)", Flow.Render, true),
            new("mic", "Headset (AirPods Pro Hands-Free AG Audio)", Flow.Capture, true),
            new("lapmic", "Microphone Array (Realtek(R) Audio)", Flow.Capture, true),
        ]);
        foreach (var role in Enum.GetValues<Role>())
        {
            b.Defaults[(Flow.Render, role)] = "spk";
            b.Defaults[(Flow.Capture, role)] = "lapmic";
        }
        return b;
    }

    [Fact]
    public void Music_mode_uses_stereo_and_leaves_everyday_mic_alone()
    {
        var b = Connected();
        var c = new AudioModeController(b, () => new PodBridgeConfig(), _ => { });
        Assert.True(c.ApplyMusicMode());

        Assert.Equal("a2dp", b.Defaults[(Flow.Render, Role.Console)]);
        Assert.Equal("a2dp", b.Defaults[(Flow.Render, Role.Multimedia)]);
        Assert.Equal("hfp", b.Defaults[(Flow.Render, Role.Communications)]);
        Assert.Equal("mic", b.Defaults[(Flow.Capture, Role.Communications)]);
        Assert.Equal("lapmic", b.Defaults[(Flow.Capture, Role.Console)]);
    }

    [Fact]
    public void Call_without_an_airpods_mic_is_reported()
    {
        // 0.4.9 field log (30 Nov): Teams call, AirPods connected, but Windows listed only their
        // stereo "Headphones" endpoint, no "Headset" mic. PodBridge still said "AirPods mic on".
        var b = new FakeBackend();
        b.Endpoints.AddRange([
            new("spk", "Speakers (Realtek(R) Audio)", Flow.Render, true),
            new("jabra", "Headphones (2- Jabra Evolve2 65)", Flow.Render, false),
            new("air", "Headphones (Ossian’s AirPods Pro - Find My)", Flow.Render, true),
            new("array", "Microphone Array (Intel® Smart Sound Technology for Digital Microphones)", Flow.Capture, true),
            new("realtek", "Microphone (Realtek(R) Audio)", Flow.Capture, false),
        ]);
        foreach (var role in Enum.GetValues<Role>())
        {
            b.Defaults[(Flow.Render, role)] = "air";
            b.Defaults[(Flow.Capture, role)] = "array";
        }
        var c = new AudioModeController(b, () => new PodBridgeConfig { DeviceName = "Ossian’s AirPods Pro - Find My" }, _ => { });

        Assert.True(c.ApplyCallMode());
        Assert.False(c.CallHasAirPodsMic);
        Assert.Equal("array", b.Defaults[(Flow.Capture, Role.Communications)]); // left alone

        var full = Connected();
        var d = new AudioModeController(full, () => new PodBridgeConfig(), _ => { });
        d.ApplyCallMode();
        Assert.True(d.CallHasAirPodsMic);
    }

    [Fact]
    public void Call_mode_points_everything_at_headset_then_restores()
    {
        var b = Connected();
        var c = new AudioModeController(b, () => new PodBridgeConfig(), _ => { });
        c.ApplyMusicMode();
        c.ApplyCallMode();

        foreach (var role in Enum.GetValues<Role>())
        {
            Assert.Equal("hfp", b.Defaults[(Flow.Render, role)]);
            Assert.Equal("mic", b.Defaults[(Flow.Capture, role)]);
        }

        c.ApplyMusicMode();
        Assert.Equal("a2dp", b.Defaults[(Flow.Render, Role.Multimedia)]);
        Assert.Equal("lapmic", b.Defaults[(Flow.Capture, Role.Console)]);
        Assert.False(c.InCallMode);
    }

    [Fact]
    public void Does_nothing_when_airpods_disconnected()
    {
        var b = Connected();
        for (int i = 0; i < b.Endpoints.Count; i++)
            if (b.Endpoints[i].Name.Contains("AirPods")) b.Endpoints[i] = b.Endpoints[i] with { Active = false };
        var c = new AudioModeController(b, () => new PodBridgeConfig(), _ => { });
        Assert.False(c.ApplyCallMode());
        Assert.Equal("spk", b.Defaults[(Flow.Render, Role.Console)]);
    }
}

public class DefaultMicTests
{
    private static FakeBackend AirPodsMicIsDefault()
    {
        var b = new FakeBackend();
        b.Endpoints.AddRange([
            new("spk", "Speakers (Realtek(R) Audio)", Flow.Render, true),
            new("air", "Headphones (Alex’s AirPods Pro - Find My)", Flow.Render, true),
            new("airmic", "Headset (Alex’s AirPods Pro - Find My)", Flow.Capture, true),
            new("dock", "Microphone (USB-C Dock Audio)", Flow.Capture, false),
            new("array", "Microphone Array (Intel® Smart Sound Technology)", Flow.Capture, true),
        ]);
        foreach (var role in Enum.GetValues<Role>())
        {
            b.Defaults[(Flow.Render, role)] = "air";
            b.Defaults[(Flow.Capture, role)] = "airmic"; // what Windows did on the user's PC
        }
        return b;
    }

    [Fact]
    public void Music_mode_moves_everyday_mic_back_to_the_pc()
    {
        var b = AirPodsMicIsDefault();
        new AudioModeController(b, () => new PodBridgeConfig(), _ => { }).ApplyMusicMode();
        Assert.Equal("array", b.Defaults[(Flow.Capture, Role.Console)]);
        Assert.Equal("array", b.Defaults[(Flow.Capture, Role.Multimedia)]);
        Assert.Equal("airmic", b.Defaults[(Flow.Capture, Role.Communications)]);
    }

    [Fact]
    public void Call_then_music_round_trip()
    {
        var b = AirPodsMicIsDefault();
        var c = new AudioModeController(b, () => new PodBridgeConfig(), _ => { });
        c.ApplyMusicMode();
        c.ApplyCallMode();
        Assert.Equal("airmic", b.Defaults[(Flow.Capture, Role.Console)]);
        c.ApplyMusicMode();
        Assert.Equal("array", b.Defaults[(Flow.Capture, Role.Console)]);
    }

    [Fact]
    public void Can_be_turned_off()
    {
        var b = AirPodsMicIsDefault();
        new AudioModeController(b, () => new PodBridgeConfig { LaptopMicOutsideCalls = false }, _ => { }).ApplyMusicMode();
        Assert.Equal("airmic", b.Defaults[(Flow.Capture, Role.Console)]);
    }
}

public class HiddenMicTests
{
    [Fact]
    public void Finds_only_this_devices_disabled_endpoints()
    {
        (string, string, Flow, string)[] all =
        [
            ("air", "Headphones (Ossian’s AirPods Pro - Find My)", Flow.Render, "active"),
            ("mic", "Headset (Ossian’s AirPods Pro - Find My)", Flow.Capture, "DISABLED"),
            ("old", "Headset (Ossian’s AirPods Pro - Find My)", Flow.Capture, "not present"),
            ("jabra", "Headset (2- Jabra Evolve2 65)", Flow.Capture, "DISABLED"),
            ("array", "Microphone Array (Intel® Smart Sound Technology for Digital Microphones)", Flow.Capture, "active"),
        ];
        Assert.Equal(["mic"], HiddenMic.DisabledAirPodsEndpoints(all, "Ossian’s AirPods Pro - Find My"));
        Assert.Empty(HiddenMic.DisabledAirPodsEndpoints(all, null));
    }
}

public class MicHealTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 15, 17, 30, TimeSpan.Zero);

    [Fact]
    public void Waits_for_a_late_mic_then_acts_once_per_connection()
    {
        var h = new MicHeal();
        Assert.Equal(MicHealAction.None, h.Tick(true, false, true, T0));
        Assert.Equal(MicHealAction.None, h.Tick(true, false, true, T0.AddSeconds(5)));      // grace
        Assert.Equal(MicHealAction.ConnectHandsFree, h.Tick(true, false, true, T0.AddSeconds(9)));
        Assert.Equal(MicHealAction.None, h.Tick(true, false, true, T0.AddSeconds(20)));     // once
        h.Tick(false, false, false, T0.AddSeconds(30));                                     // disconnected
        h.Tick(true, false, false, T0.AddSeconds(40));
        Assert.Equal(MicHealAction.NeedsReconnect, h.Tick(true, false, false, T0.AddSeconds(49)));
    }

    [Fact]
    public void Nothing_to_do_when_the_mic_arrives()
    {
        var h = new MicHeal();
        h.Tick(true, false, true, T0);
        Assert.Equal(MicHealAction.None, h.Tick(true, true, false, T0.AddSeconds(10)));
    }
}

public class HighQualityCallsTests
{
    private static PodBridgeConfig ThisPc() => new() { CallMic = CallMicSource.ThisPc };

    private static FakeBackend Connected()
    {
        var b = new FakeBackend();
        b.Endpoints.AddRange([
            new("spk", "Speakers (Realtek(R) Audio)", Flow.Render, true),
            new("a2dp", "Headphones (AirPods Pro)", Flow.Render, true),
            new("hfp", "Headset (AirPods Pro Hands-Free AG Audio)", Flow.Render, true),
            new("mic", "Headset (AirPods Pro Hands-Free AG Audio)", Flow.Capture, true),
            new("lapmic", "Microphone Array (Realtek(R) Audio)", Flow.Capture, true),
        ]);
        foreach (var role in Enum.GetValues<Role>())
        {
            b.Defaults[(Flow.Render, role)] = "spk";
            b.Defaults[(Flow.Capture, role)] = "lapmic";
        }
        return b;
    }

    [Fact]
    public void Default_is_the_airpods_mic() =>
        Assert.Equal(CallMicSource.AirPods, new PodBridgeConfig().CallMic);

    [Fact]
    public void Setting_survives_a_save()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(ThisPc());
        Assert.Contains("\"CallMic\":\"ThisPc\"", json);
        Assert.Equal(CallMicSource.ThisPc, System.Text.Json.JsonSerializer.Deserialize<PodBridgeConfig>(json)!.CallMic);
    }

    [Fact]
    public void Call_keeps_stereo_and_uses_the_pc_mic_for_every_role()
    {
        var b = Connected();
        var c = new AudioModeController(b, ThisPc, _ => { });
        c.ApplyMusicMode();
        Assert.True(c.ApplyCallMode());

        foreach (var role in Enum.GetValues<Role>())
        {
            Assert.Equal("a2dp", b.Defaults[(Flow.Render, role)]);
            Assert.Equal("lapmic", b.Defaults[(Flow.Capture, role)]);
        }
        Assert.True(c.CallUsesPcMic);
        Assert.False(c.CallHasAirPodsMic); // so the silent-AirPods-mic warning stays quiet
    }

    [Fact]
    public void Hands_free_is_never_a_default_outside_calls_either()
    {
        // Teams opens the *communications* device when a call starts, before PodBridge notices the
        // call: that must not be the hands-free link, or the AirPods drop to mono for a moment.
        var b = Connected();
        new AudioModeController(b, ThisPc, _ => { }).ApplyMusicMode();
        Assert.Equal("a2dp", b.Defaults[(Flow.Render, Role.Communications)]);
        Assert.Equal("lapmic", b.Defaults[(Flow.Capture, Role.Communications)]);
        Assert.Equal("a2dp", b.Defaults[(Flow.Render, Role.Console)]);
    }

    [Fact]
    public void Airpods_mic_is_the_fallback_when_the_pc_has_none()
    {
        var b = Connected();
        b.Endpoints.RemoveAll(e => e.Id == "lapmic");
        foreach (var role in Enum.GetValues<Role>()) b.Defaults[(Flow.Capture, role)] = "mic";
        var c = new AudioModeController(b, ThisPc, _ => { });
        c.ApplyCallMode();
        Assert.False(c.CallUsesPcMic);
        Assert.True(c.CallHasAirPodsMic);
        Assert.Equal("hfp", b.Defaults[(Flow.Render, Role.Communications)]);
        Assert.Equal("mic", b.Defaults[(Flow.Capture, Role.Communications)]);
    }

    [Fact]
    public void Missing_airpods_mic_does_not_matter()
    {
        // 0.4.10 field log: only the stereo endpoint is active. With high-quality calls that's fine.
        var b = new FakeBackend();
        b.Endpoints.AddRange([
            new("spk", "Speakers (Realtek(R) Audio)", Flow.Render, true),
            new("air", "Headphones (Ossian’s AirPods Pro - Find My)", Flow.Render, true),
            new("array", "Microphone Array (Intel® Smart Sound Technology for Digital Microphones)", Flow.Capture, true),
        ]);
        foreach (var role in Enum.GetValues<Role>())
        {
            b.Defaults[(Flow.Render, role)] = "spk";
            b.Defaults[(Flow.Capture, role)] = "array";
        }
        var c = new AudioModeController(b, () => new PodBridgeConfig
            { DeviceName = "Ossian’s AirPods Pro - Find My", CallMic = CallMicSource.ThisPc }, _ => { });
        c.ApplyCallMode();
        Assert.True(c.CallUsesPcMic);
        Assert.Equal("air", b.Defaults[(Flow.Render, Role.Communications)]);
        Assert.Equal("array", b.Defaults[(Flow.Capture, Role.Communications)]);
    }

    [Fact]
    public void Prefers_the_mic_that_was_default_before_the_call()
    {
        var b = Connected();
        b.Endpoints.Add(new("dock", "Microphone (USB-C Dock Audio)", Flow.Capture, true));
        b.Defaults[(Flow.Capture, Role.Console)] = "dock";
        var c = new AudioModeController(b, ThisPc, _ => { });
        c.ApplyCallMode();
        Assert.Equal("dock", b.Defaults[(Flow.Capture, Role.Communications)]);
    }

    [Fact]
    public void Back_to_music_restores_stereo_and_pc_mic()
    {
        var b = Connected();
        var c = new AudioModeController(b, ThisPc, _ => { });
        c.ApplyCallMode();
        c.ApplyMusicMode();
        Assert.False(c.InCallMode);
        Assert.Equal("a2dp", b.Defaults[(Flow.Render, Role.Multimedia)]);
        Assert.Equal("lapmic", b.Defaults[(Flow.Capture, Role.Console)]);
        Assert.True(c.CallUsesPcMic); // still describes the call that just ended
    }
}

public class DeviceRenameTests
{
    [Fact]
    public void Same_airpods_with_and_without_the_find_my_suffix()
    {
        // 0.5.2 field log (30 Nov): config says "Ossian’s AirPods Pro - Find My"; Windows now lists
        // "Headphones (Ossian’s AirPods Pro)" (unplugged), the "- Find My" endpoints are not present.
        AudioEndpoint[] endpoints =
        [
            new("spk", "Speakers (Realtek(R) Audio)", Flow.Render, true),
            new("air", "Headphones (Ossian’s AirPods Pro)", Flow.Render, false),
            new("jabra", "Headphones (2- Jabra Evolve2 65)", Flow.Render, false),
            new("array", "Microphone Array (Intel® Smart Sound Technology for Digital Microphones)", Flow.Capture, true),
        ];
        var r = EndpointResolver.Resolve(endpoints, new PodBridgeConfig { DeviceName = "Ossian’s AirPods Pro - Find My" });
        Assert.NotNull(r);
        Assert.Equal("air", r!.MusicOutput!.Id);
        Assert.Null(r.Mic);

        // And the other way round.
        Assert.True(EndpointResolver.BelongsTo("Headset (Ossian’s AirPods Pro - Find My Hands-Free)", "Ossian’s AirPods Pro"));
        Assert.False(EndpointResolver.BelongsTo("Headphones (Ossian’s AirPods Pro 2)", "Ossian’s AirPods Pro"));
        Assert.False(EndpointResolver.BelongsTo("Headphones (Ossian’s AirPods Pro)", null));
    }

    [Fact]
    public void Connected_endpoint_wins_over_an_old_unplugged_one()
    {
        AudioEndpoint[] endpoints =
        [
            new("old", "Headphones (Ossian’s AirPods Pro - Find My)", Flow.Render, false),
            new("new", "Headphones (Ossian’s AirPods Pro)", Flow.Render, true),
        ];
        var r = EndpointResolver.Resolve(endpoints, new PodBridgeConfig { DeviceName = "Ossian’s AirPods Pro - Find My" });
        Assert.Equal("new", r!.MusicOutput!.Id);
    }
}
