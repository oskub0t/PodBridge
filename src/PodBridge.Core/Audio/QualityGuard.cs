namespace PodBridge.Core.Audio;

/// <summary>A process with an audio session on the AirPods mic.</summary>
/// <param name="Name">Friendly name (file description, else process name).</param>
/// <param name="Path">Full exe path, or the process name if Windows wouldn't tell.</param>
public sealed record MicHolder(int ProcessId, string Name, string Path);

/// <param name="Opened">Apps that started using the AirPods mic since the last observation.</param>
/// <param name="Closed">Names of apps that stopped.</param>
/// <param name="Warn">Apps to tell the user about now.</param>
public sealed record QualityGuardUpdate(IReadOnlyList<MicHolder> Opened, IReadOnlyList<string> Closed, IReadOnlyList<MicHolder> Warn);

/// <summary>
/// Outside calls, any app that opens the AirPods mic drops Bluetooth to mono hands-free audio for
/// everything. Tells the user which app did it, once per app per hour and once per continuous use;
/// never for the call apps, never during a call.
/// </summary>
public sealed class QualityGuard
{
    public static readonly TimeSpan RepeatAfter = TimeSpan.FromHours(1);

    private readonly Dictionary<string, DateTimeOffset> _warnedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _warnedThisUse = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, MicHolder> _current = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<MicHolder> Current => _current.Values;

    public static bool IsCallApp(MicHolder h, IEnumerable<string> callApps) =>
        callApps.Any(a => !string.IsNullOrWhiteSpace(a) &&
                          (h.Path.Contains(a, StringComparison.OrdinalIgnoreCase) ||
                           h.Name.Contains(a, StringComparison.OrdinalIgnoreCase)));

    public QualityGuardUpdate Observe(IEnumerable<MicHolder> holders, bool inCall, IReadOnlyList<string> callApps, DateTimeOffset now)
    {
        var next = new Dictionary<string, MicHolder>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in holders) next.TryAdd(h.Name, h);

        var opened = next.Values.Where(h => !_current.ContainsKey(h.Name)).ToList();
        var closed = _current.Keys.Where(k => !next.ContainsKey(k)).ToList();
        foreach (var k in closed) _warnedThisUse.Remove(k);
        _current = next;

        var warn = new List<MicHolder>();
        if (!inCall)
            foreach (var h in next.Values)
            {
                if (IsCallApp(h, callApps) || _warnedThisUse.Contains(h.Name)) continue;
                if (_warnedAt.TryGetValue(h.Name, out var at) && now - at < RepeatAfter) continue;
                _warnedAt[h.Name] = now;
                _warnedThisUse.Add(h.Name);
                warn.Add(h);
            }
        return new QualityGuardUpdate(opened, closed, warn);
    }
}
