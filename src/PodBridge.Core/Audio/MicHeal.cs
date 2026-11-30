namespace PodBridge.Core.Audio;

public enum MicHealAction { None, ConnectHandsFree, NeedsReconnect }

/// <summary>
/// AirPods sometimes connect with only their stereo link; the hands-free link that carries the mic
/// doesn't come up (0.4.10 field logs, 30 Nov). A reconnect fixes it (owner). Decides, once per
/// connection and after a grace period (the mic is often a moment behind the stereo link), what to
/// do: ask the hands-free driver to connect when its endpoint exists but is unplugged (doesn't
/// interrupt the stereo sound), or report that a full reconnect is needed when it's absent.
/// </summary>
public sealed class MicHeal
{
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(8);
    private DateTimeOffset? _connectedSince;
    private bool _acted;

    /// <param name="handsFreeUnplugged">Windows lists the AirPods' "Headset" endpoint as unplugged
    /// (driver present, link down). False when it's "not present".</param>
    public MicHealAction Tick(bool connected, bool hasMic, bool handsFreeUnplugged, DateTimeOffset now)
    {
        if (!connected) { _connectedSince = null; _acted = false; return MicHealAction.None; }
        _connectedSince ??= now;
        if (hasMic || _acted || now - _connectedSince < Grace) return MicHealAction.None;
        _acted = true;
        return handsFreeUnplugged ? MicHealAction.ConnectHandsFree : MicHealAction.NeedsReconnect;
    }
}
