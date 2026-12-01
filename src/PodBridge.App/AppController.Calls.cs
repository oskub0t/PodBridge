using System.Text;
using PodBridge.App.Platform;
using PodBridge.App.Ui;
using PodBridge.Core;
using PodBridge.Core.Audio;
using PodBridge.Core.Calls;

namespace PodBridge.App;

/// <summary>
/// "Calls that just work":
///   - mic repair: connected without the AirPods mic (hands-free link never came up) → at a quiet
///     moment, disconnect and reconnect them (MicRepair decides when, this file does it);
///   - high-quality calls: CallMic = ThisPc keeps the AirPods in stereo and records with the PC's mic
///     (AudioModeController); here only the notices and following a change of the setting;
///   - quality guard: tells you which app opened the AirPods mic outside a call (that drops
///     Bluetooth to mono for everything).
/// </summary>
internal sealed partial class AppController
{
    private static readonly TimeSpan GuardInterval = TimeSpan.FromSeconds(3);
    private const float SilencePeak = 1e-4f;

    private readonly MicRepair _micRepair = new();
    private readonly QualityGuard _qualityGuard = new();
    private readonly MicSessions _micSessions = new();
    private string? _micRepairDevice;
    private DateTimeOffset _guardCheckAt = DateTimeOffset.MinValue;
    private IReadOnlyList<MicUsageEntry>? _guardEntries;
    private CallMicSource? _appliedCallMic;

    /// <summary>The mic repair has the AirPods offline on purpose: not a reason to offer
    /// "Move to This PC" or to treat it as the user disconnecting.</summary>
    private bool MicRepairBusy => _micRepair.Busy;

    private bool AnyCallMode => InCall || _mode.InCallMode || _manualCallMode;

    /// <summary>Called every tick, after UpdateConnection and HealMic.</summary>
    private void TickCalls(DateTimeOffset now)
    {
        FollowCallMicSetting();
        TickMicRepair(now);
        GuardQuality(now);
    }

    // ---------------- Mic repair (full reconnect) ----------------

    /// <summary>MicHeal: connected ≥8 s, no AirPods mic, and its hands-free endpoint isn't even
    /// present. Only a reconnect brings it back.</summary>
    private void RequestMicRepair()
    {
        if (_cfg.CallMic == CallMicSource.ThisPc)
        {
            EarLog("mic repair skipped: calls use this PC's mic, so the AirPods mic isn't needed");
            return;
        }
        _micRepairDevice = _endpoints?.DeviceName ?? _cfg.DeviceName;
        EarLog(_micRepair.Request());
    }

    private void TickMicRepair(DateTimeOffset now)
    {
        var before = _micRepair.State;
        if (before == MicRepairState.Idle) return;
        string? busy = _micRepair.Pending ? RepairBusyReason() : null;
        var step = _micRepair.Tick(_connected, _endpoints?.Mic?.Active == true, busy, now);
        if (step.Note is not null) EarLog(step.Note);

        switch (step.Command)
        {
            case MicRepairCommand.Disconnect:
                // Directly, not Disconnect(): this must not count as the user disconnecting
                // (_manualDisconnectAt would hold off auto-connect for two minutes).
                if (RequestRepairConnection(connect: false) == 0)
                    EarLog(_micRepair.Refused(MicRepairCommand.Disconnect));
                else
                    Hud.Show("Reconnecting your AirPods to restore the mic", "Sound stops for a few seconds.", HudKind.Info, 5);
                break;
            case MicRepairCommand.Connect:
                if (RequestRepairConnection(connect: true) == 0)
                    EarLog(_micRepair.Refused(MicRepairCommand.Connect));
                break;
        }

        if (_micRepair.State == before) return;
        switch (_micRepair.Outcome)
        {
            case MicRepairOutcome.MicBack:
                Hud.Show("AirPods mic restored", null, HudKind.Info, 3);
                break;
            case MicRepairOutcome.DidNotReconnect or MicRepairOutcome.ConnectRefused:
                Hud.Show("Couldn't reconnect your AirPods",
                    "Connect them from the PodBridge menu or Bluetooth settings.", HudKind.Warning, 8);
                break;
            case MicRepairOutcome.StillNoMic:
                Hud.Show("AirPods mic still missing",
                    "Reconnecting didn't bring it back. Removing and pairing them again in Bluetooth settings does.",
                    HudKind.Warning, 8);
                break;
        }
    }

    /// <summary>Why a few seconds without sound would hurt right now, or null if it wouldn't.</summary>
    private string? RepairBusyReason()
    {
        if (AnyCallMode) return "in a call";
        if (_micEntries.Any(e => e.InUse)) return "an app is using a microphone";
        if (_media.AnyPlaying) return "something is playing";
        foreach (var output in new[] { _endpoints?.MusicOutput, _endpoints?.CallOutput })
            if (output is { Active: true } && _audio.GetPeak(output.Id) > SilencePeak)
                return "sound is playing on the AirPods";
        return null;
    }

    private int RequestRepairConnection(bool connect)
    {
        string? device = _micRepairDevice ?? _endpoints?.DeviceName ?? _cfg.DeviceName;
        if (device is null) { EarLog("mic repair: AirPods not found among Windows' audio devices"); return 0; }
        int ok = _audio.RequestConnection(_audio.GetEndpoints().Where(e =>
            EndpointResolver.BelongsTo(e.Name, device)), connect);
        EarLog($"mic repair: {(connect ? "connect" : "disconnect")} requested: {_audio.LastRequestSummary}");
        return ok;
    }

    // ---------------- High-quality calls ----------------

    /// <summary>Settings changed which mic calls use: apply it now, not only at the next call.</summary>
    private void FollowCallMicSetting()
    {
        if (_appliedCallMic == _cfg.CallMic) return;
        bool first = _appliedCallMic is null;
        _appliedCallMic = _cfg.CallMic;
        if (first || !_connected || _waitingForEars) return;
        EarLog($"calls now use {(_cfg.CallMic == CallMicSource.ThisPc ? "this PC's mic (AirPods stay in stereo)" : "the AirPods mic")}");
        if (_mode.InCallMode) _mode.ApplyCallMode(); else _mode.ApplyMusicMode();
    }

    private void ShowCallModeNotice(string app)
    {
        string name = FriendlyApp(app);
        if (_mode.CallUsesPcMic)
        {
            Hud.Show("High-quality call", $"You hear {name} in stereo. It uses this PC's mic.");
        }
        else if (_mode.CallHasAirPodsMic)
        {
            Hud.Show("Call mode", $"AirPods mic on for {name}");
        }
        else
        {
            Log.Write("Call mode: Windows offers no AirPods microphone");
            Hud.Show("No AirPods microphone",
                $"Windows isn't offering the AirPods mic right now, so {name} uses this PC's mic. " +
                (_micRepair.Pending
                    ? "PodBridge reconnects the AirPods after the call to bring it back."
                    : "Try reconnecting the AirPods to get it back.") +
                " If your iPhone is nearby with Bluetooth on, it may be holding the AirPods' call connection.",
                HudKind.Warning, 10);
        }
    }

    private void ShowMusicRestoredNotice()
    {
        // With high-quality calls the AirPods never left stereo: nothing to announce.
        if (!_mode.CallUsesPcMic) Hud.Show("Music mode", "High-quality stereo restored");
    }

    // ---------------- Quality guard ----------------

    /// <summary>
    /// Who has the AirPods mic open outside a call. Cheap: no COM at all unless Windows' mic-usage
    /// record says some app is recording; then at most every 3 s (sooner once when that record changes).
    /// </summary>
    private void GuardQuality(DateTimeOffset now)
    {
        if (AnyCallMode) return; // the call app is meant to hold it; look again after the call

        IReadOnlyList<MicHolder> holders = [];
        if (_connected && _endpoints?.Mic is { Active: true } mic && _micEntries.Any(e => e.InUse))
        {
            bool recordChanged = !ReferenceEquals(_micEntries, _guardEntries);
            var since = now - _guardCheckAt;
            if (since < TimeSpan.FromSeconds(1) || (!recordChanged && since < GuardInterval)) return;
            _guardCheckAt = now;
            _guardEntries = _micEntries;
            holders = _micSessions.List(mic.Id, activeOnly: true).Select(x => x.Holder).ToList();
        }
        else if (_qualityGuard.Current.Count == 0) return;

        var update = _qualityGuard.Observe(holders, inCall: false, _cfg.CallApps, now);
        foreach (var h in update.Opened)
            EarLog($"AirPods mic opened by {h.Name} (pid {h.ProcessId})" +
                   (QualityGuard.IsCallApp(h, _cfg.CallApps) ? ", a call app" : " → AirPods drop to mono call quality"));
        foreach (var name in update.Closed) EarLog($"AirPods mic released by {name}");
        foreach (var h in update.Warn)
        {
            EarLog($"→ told the user {h.Name} switched the AirPods to call quality");
            Hud.Show($"{h.Name} switched your AirPods to call quality",
                "Set it to use this PC's mic to keep stereo sound.", HudKind.Info, 7);
        }
    }

    // ---------------- Diagnostics ----------------

    private void AppendCallsDiagnostics(StringBuilder sb)
    {
        sb.AppendLine().AppendLine(
            $"Calls use: {(_cfg.CallMic == CallMicSource.ThisPc ? "this PC's mic (high-quality calls)" : "AirPods mic")}; " +
            $"last call mode: {(_mode.CallUsesPcMic ? "PC mic + stereo" : _mode.CallHasAirPodsMic ? "AirPods mic" : "no AirPods mic")}");
        sb.AppendLine($"Mic repair: {_micRepair.Describe()}");
        sb.AppendLine("Apps with a session on the AirPods mic (Active = holding it now):");
        if (_endpoints?.Mic is not { } mic) { sb.AppendLine("  (no AirPods mic in Windows right now)"); return; }
        var sessions = _micSessions.List(mic.Id, activeOnly: false);
        if (sessions.Count == 0) sb.AppendLine("  none");
        foreach (var (h, state) in sessions)
            sb.AppendLine($"  {h.Name} (pid {h.ProcessId}, {state}{(QualityGuard.IsCallApp(h, _cfg.CallApps) ? ", call app" : "")})  {h.Path}");
    }
}
