using System.Text.Json.Serialization;
using PodBridge.Core.Features;

namespace PodBridge.Core;

public sealed class PodBridgeConfig
{
    /// <summary>BLE model ID of *your* AirPods. Set by "Learn my AirPods". Null = not learned yet.</summary>
    public ushort? MyModelId { get; set; }

    /// <summary>
    /// The Bluetooth name Windows shows, e.g. "AirPods Pro" or "Sam's AirPods Pro". Used to find the
    /// audio endpoints. Null = auto-detect (first endpoint whose name contains "AirPods").
    /// </summary>
    public string? DeviceName { get; set; }

    /// <summary>Ignore adverts weaker than this. -70 dBm ≈ same desk. Raise to -60 if a neighbour's
    /// identical AirPods still trigger it.</summary>
    public short MinRssi { get; set; } = -70;

    /// <summary>Seconds without adverts before the next one counts as "case opened" again.</summary>
    public int AbsenceSeconds { get; set; } = 30;

    /// <summary>Connect automatically at all ("Never" in Settings turns this off).</summary>
    public bool AutoConnect { get; set; } = true;

    /// <summary>When automatic connecting happens: when a bud goes in (default) or when the case opens.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<ConnectTrigger>))]
    public ConnectTrigger ConnectWhen { get; set; } = ConnectTrigger.PutInEar;
    public bool ShowPopup { get; set; } = true;
    public bool AutoCallMode { get; set; } = true;

    /// <summary>Pause when an AirPod comes out, resume when it goes back in.</summary>
    public bool EarDetection { get; set; } = true;

    /// <summary>What to do when you're wearing your AirPods elsewhere and this PC starts playing.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<SwitchPolicy>))]
    public SwitchPolicy ConnectToThisPc { get; set; } = SwitchPolicy.Ask;

    public bool LowBatteryAlerts { get; set; } = true;

    /// <summary>Ask GitHub once a day whether a newer release exists. The only network use.</summary>
    public bool CheckForUpdates { get; set; } = true;

    public DateTimeOffset? LastUpdateCheck { get; set; }

    /// <summary>
    /// Outside calls, keep the PC's own mic as the default recording device so apps that open the
    /// default mic don't drop the AirPods to mono. Calls still switch to the AirPods mic.
    /// </summary>
    public bool LaptopMicOutsideCalls { get; set; } = true;

    /// <summary>
    /// Which mic calls use. AirPods (default): call mode switches to the AirPods' hands-free link,
    /// which is mono. ThisPc ("high-quality calls"): the AirPods stay on stereo "Headphones" and the
    /// PC's own mic records, so you hear the call in stereo but the PC's mic picks up the room.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<CallMicSource>))]
    public CallMicSource CallMic { get; set; } = CallMicSource.AirPods;

    /// <summary>
    /// Advanced features (noise control, Conversation Awareness, exact battery, instant ear
    /// detection). OFF by default, and only usable once the separately installed PodBridge driver
    /// is present, which needs administrator rights to install. Without it PodBridge runs the
    /// no-admin features only.
    /// </summary>
    public bool AdvancedFeatures { get; set; }

    /// <summary>
    /// Lock this PC when you walk away wearing your AirPods (opt-in). Rules and guards: see
    /// <see cref="Features.WalkAwayLock"/>.
    /// </summary>
    public bool WalkAwayLock { get; set; }

    /// <summary>Seconds without your AirPods nearby before the walk-away lock locks (10–600).</summary>
    public int WalkAwayLockSeconds { get; set; } = 30;

    /// <summary>Windows 11 Acrylic/Mica behind cards. Turn off if your PC renders them oddly.</summary>
    public bool UseSystemMaterials { get; set; } = true;

    /// <summary>3D-rendered artwork ("fancy"); off = the simple drawn icons ("performance").</summary>
    public bool FancyArtwork { get; set; } = true;

    /// <summary>
    /// Ask Windows to deliver only Apple Bluetooth advertisements. Turn off if your AirPods are
    /// noticed less reliably with it (some adapters filter in hardware with different timing).
    /// </summary>
    public bool BluetoothFilter { get; set; } = true;

    /// <summary>
    /// Substrings matched against the microphone-usage keys Windows keeps per app. New Teams is the
    /// packaged app "MSTeams_8wekyb3d8bbwe"; classic Teams shows up as a path ending in Teams.exe.
    /// </summary>
    public List<string> CallApps { get; set; } = ["MSTeams", "Teams.exe", "Zoom.exe", "slack", "Webex"];

    /// <summary>Warn if the AirPods mic stays silent this long during a call (0 = off).</summary>
    public int SilentMicWarningSeconds { get; set; } = 20;

    /// <summary>
    /// EXPERIMENTAL, off by default. While a PowerPoint slide show is in front, AirPods stem presses
    /// turn slides (one or two presses: next, three: previous) instead of playing or skipping music.
    /// Listens to media keys through a low-level keyboard hook (no admin) only while on.
    /// </summary>
    public bool PresentationClicker { get; set; }

    /// <summary>EXPERIMENTAL, off by default. "Find My AirPods": a warmer/colder meter per pod, from the Bluetooth signal.</summary>
    public bool FindMyPods { get; set; }

    /// <summary>Optional exact endpoint names, if auto-detection picks the wrong ones.</summary>
    public string? MusicOutputName { get; set; }
    public string? CallOutputName { get; set; }
    public string? MicName { get; set; }

    /// <summary>Extra model names, e.g. { "0x2720": "AirPods Pro 3" } once you have learned it.</summary>
    public Dictionary<string, string> ModelNames { get; set; } = [];

    public IReadOnlyDictionary<ushort, string> ParsedModelNames() =>
        ModelNames
            .Select(kv => (ok: TryParseHex(kv.Key, out var id), id, kv.Value))
            .Where(x => x.ok)
            .ToDictionary(x => x.id, x => x.Value);

    private static bool TryParseHex(string s, out ushort id)
    {
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return ushort.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out id);
    }
}

public enum CallMicSource
{
    /// <summary>The AirPods mic (Bluetooth hands-free: mono sound during the call).</summary>
    AirPods,
    /// <summary>This PC's own mic; the AirPods keep playing in stereo.</summary>
    ThisPc,
}
