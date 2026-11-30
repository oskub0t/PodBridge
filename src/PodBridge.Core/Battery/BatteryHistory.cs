using System.Buffers;
using System.Text;
using System.Text.Json;
using PodBridge.Core.Ble;

namespace PodBridge.Core.Battery;

public enum BatteryPart : byte { Left = 0, Right = 1, Case = 2 }

/// <summary>One recorded reading of one part. <see cref="InEar"/> is false while charging.</summary>
public readonly record struct BatterySample(DateTimeOffset At, BatteryPart Part, int Percent, bool Charging, bool InEar);

/// <summary>
/// A week of battery readings per part (left, right, case), for the time-left estimate and the
/// 24-hour chart. Adverts arrive several times a second, so a part is recorded only when its level,
/// charging or in-ear state changes, plus a heartbeat every <see cref="Heartbeat"/> while it's heard.
/// The heartbeat is what tells "heard all along at 80 %" apart from "away, no idea": two samples
/// further apart than <see cref="MaxGap"/> mean the AirPods weren't heard in between.
///
/// In-ear changes must hold for <see cref="EarDebounce"/> before they count: a pod in the case uses
/// the in-ear bits differently (see EarStateMerger), and a flapping bit must not fill the file.
/// </summary>
public sealed class BatteryHistory
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    public static readonly TimeSpan Heartbeat = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan EarDebounce = TimeSpan.FromSeconds(30);

    /// <summary>Samples further apart than this have an unobserved gap between them.</summary>
    public static readonly TimeSpan MaxGap = Heartbeat * 2 + TimeSpan.FromMinutes(1);

    private static readonly TimeSpan PendingSilence = TimeSpan.FromSeconds(45);

    /// <summary>Hard cap, whatever happens (~20 bytes each on disk).</summary>
    public const int MaxSamples = 8000;

    private const int FormatVersion = 1;
    private const int Parts = 3;

    private readonly List<BatterySample> _samples = [];
    private readonly BatterySample?[] _last = new BatterySample?[Parts];
    private readonly (bool InEar, DateTimeOffset Since)?[] _pendingEar = new (bool, DateTimeOffset)?[Parts];
    private readonly DateTimeOffset?[] _lastHeard = new DateTimeOffset?[Parts];

    /// <summary>The AirPods the history belongs to; a different model starts a new history.</summary>
    public ushort? ModelId { get; private set; }

    /// <summary>Changes whenever a sample is added or removed (cheap cache key for the UI).</summary>
    public int Version { get; private set; }

    /// <summary>Something changed since the last <see cref="MarkSaved"/>.</summary>
    public bool Dirty { get; private set; }

    public IReadOnlyList<BatterySample> Samples => _samples;

    public void MarkSaved() => Dirty = false;

    /// <summary>When the part's level was last heard at all (recorded or not). Not persisted.</summary>
    public DateTimeOffset? LastHeard(BatteryPart part) => _lastHeard[(int)part];

    /// <summary>The latest recorded sample of a part.</summary>
    public BatterySample? Last(BatteryPart part) => _last[(int)part];

    /// <returns>True if a sample was recorded.</returns>
    public bool Observe(AirPodsStatus s)
    {
        if (ModelId != s.ModelId)
        {
            if (ModelId is not null) Clear();
            ModelId = s.ModelId;
            Dirty = true;
        }
        bool added = Observe(BatteryPart.Left, s.LeftPercent, s.LeftCharging, s.LeftInEar && !s.LeftCharging, s.Timestamp);
        added |= Observe(BatteryPart.Right, s.RightPercent, s.RightCharging, s.RightInEar && !s.RightCharging, s.Timestamp);
        added |= Observe(BatteryPart.Case, s.CasePercent, s.CaseCharging, false, s.Timestamp);
        return added;
    }

    public bool Observe(BatteryPart part, int? percent, bool charging, bool inEar, DateTimeOffset at)
    {
        if (percent is not int raw) return false;
        int p = Math.Clamp(raw, 0, 100);
        int i = (int)part;
        if (charging) inEar = false;
        var last = _last[i];
        if (last is { } l && at < l.At) return false; // out of order: ignore
        // A pending in-ear change must be seen continuously; after a silence it starts over.
        if (_lastHeard[i] is not { } heard || at - heard > PendingSilence) _pendingEar[i] = null;
        _lastHeard[i] = at;

        if (last is not { } prev)
        {
            _pendingEar[i] = null;
            return Add(new BatterySample(at, part, p, charging, inEar));
        }

        // A change of charging is unambiguous (pod went into or out of the case): take its ear state as is.
        if (charging != prev.Charging)
        {
            _pendingEar[i] = null;
            return Add(new BatterySample(at, part, p, charging, inEar));
        }

        bool ear = prev.InEar;
        var when = at;
        if (inEar == prev.InEar) _pendingEar[i] = null;
        else
        {
            if (_pendingEar[i] is not { } pending || pending.InEar != inEar) _pendingEar[i] = pending = (inEar, at);
            if (at - pending.Since >= EarDebounce)
            {
                // The change happened when it was first seen, not when it was confirmed.
                ear = inEar;
                when = pending.Since > prev.At ? pending.Since : prev.At;
                _pendingEar[i] = null;
            }
        }

        if (ear != prev.InEar)
        {
            Add(new BatterySample(when, part, prev.Percent, charging, ear));
            if (p == prev.Percent) return true;
            return Add(new BatterySample(at, part, p, charging, ear));
        }
        if (p != prev.Percent || at - prev.At >= Heartbeat)
            return Add(new BatterySample(at, part, p, charging, ear));
        return false;
    }

    private bool Add(BatterySample s)
    {
        _samples.Add(s);
        _last[(int)s.Part] = s;
        Prune(s.At);
        Version++;
        Dirty = true;
        return true;
    }

    private void Prune(DateTimeOffset now)
    {
        var cutoff = now - Retention;
        int drop = 0;
        while (drop < _samples.Count && _samples[drop].At < cutoff) drop++;
        drop = Math.Max(drop, _samples.Count - MaxSamples);
        if (drop > 0) _samples.RemoveRange(0, drop);
    }

    public void Clear()
    {
        _samples.Clear();
        Array.Clear(_last);
        Array.Clear(_pendingEar);
        Array.Clear(_lastHeard);
        ModelId = null;
        Version++;
        Dirty = true;
    }

    // ---------------- Persistence ----------------
    // {"v":1,"model":10016,"s":[[unixSeconds,part,percent,flags],...]}   flags: 1 = charging, 2 = in ear
    // Compact (a week is tens of KB) and checked entry by entry on load, so a damaged entry costs
    // one sample rather than the whole history.

    public string ToJson()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("v", FormatVersion);
            if (ModelId is ushort m) w.WriteNumber("model", m);
            w.WriteStartArray("s");
            foreach (var s in _samples)
            {
                w.WriteStartArray();
                w.WriteNumberValue(s.At.ToUnixTimeSeconds());
                w.WriteNumberValue((int)s.Part);
                w.WriteNumberValue(s.Percent);
                w.WriteNumberValue((s.Charging ? 1 : 0) | (s.InEar ? 2 : 0));
                w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Reads a saved history. Never throws: unreadable files give an empty history and a
    /// <paramref name="problem"/>; bad entries (wrong shape, out of range, in the future) are skipped.
    /// </summary>
    public static BatteryHistory FromJson(string? json, DateTimeOffset now, out string? problem)
    {
        problem = null;
        var h = new BatteryHistory();
        if (string.IsNullOrWhiteSpace(json)) return h;
        var loaded = new List<BatterySample>();
        int skipped = 0;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { problem = "not a history file"; return h; }
            if (root.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.Number &&
                v.TryGetInt32(out int ver) && ver > FormatVersion)
            {
                problem = $"written by a newer version (format {ver})";
                return h;
            }
            if (root.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.Number &&
                model.TryGetUInt16(out ushort id))
                h.ModelId = id;
            if (!root.TryGetProperty("s", out var arr) || arr.ValueKind != JsonValueKind.Array) return h;
            foreach (var e in arr.EnumerateArray())
            {
                if (TryRead(e, now, out var s)) loaded.Add(s);
                else skipped++;
            }
        }
        catch (JsonException ex)
        {
            problem = $"unreadable ({ex.Message})";
            return new BatteryHistory();
        }

        var cutoff = now - Retention;
        foreach (var s in loaded.OrderBy(x => x.At)) // stable: samples at the same second keep their order
            if (s.At >= cutoff) h._samples.Add(s);
        if (h._samples.Count > MaxSamples) h._samples.RemoveRange(0, h._samples.Count - MaxSamples);
        foreach (var s in h._samples) h._last[(int)s.Part] = s;
        if (skipped > 0) problem = $"{skipped} damaged entr{(skipped == 1 ? "y" : "ies")} skipped";
        return h;
    }

    private static bool TryRead(JsonElement e, DateTimeOffset now, out BatterySample s)
    {
        s = default;
        if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() != 4) return false;
        foreach (var x in e.EnumerateArray()) if (x.ValueKind != JsonValueKind.Number) return false;
        if (!e[0].TryGetInt64(out long t) || !e[1].TryGetInt32(out int part) ||
            !e[2].TryGetInt32(out int pct) || !e[3].TryGetInt32(out int flags))
            return false;
        if (part is < 0 or >= Parts || pct is < 0 or > 100 || flags is < 0 or > 3) return false;
        if (t < 0 || t > now.ToUnixTimeSeconds() + 3600) return false; // a clock that ran ahead
        bool charging = (flags & 1) != 0;
        s = new BatterySample(DateTimeOffset.FromUnixTimeSeconds(t), (BatteryPart)part, pct, charging,
            (flags & 2) != 0 && !charging);
        return true;
    }
}
