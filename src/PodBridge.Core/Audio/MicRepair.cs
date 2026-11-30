namespace PodBridge.Core.Audio;

public enum MicRepairState { Idle, WaitingForSafeMoment, Disconnecting, Reconnecting, Done, Failed }

/// <summary>What the app must do now.</summary>
public enum MicRepairCommand { None, Disconnect, Connect }

public enum MicRepairOutcome { None, MicBack, MicCameBackByItself, DisconnectRefused, ConnectRefused, DidNotReconnect, StillNoMic }

/// <param name="Note">A line for the diagnostics timeline, or null.</param>
public readonly record struct MicRepairStep(MicRepairCommand Command, string? Note)
{
    public static readonly MicRepairStep Nothing = new(MicRepairCommand.None, null);
}

/// <summary>
/// The full reconnect that brings back an AirPods mic whose hands-free link didn't come up (0.4.10/
/// 0.4.11 field logs: every "Headset" endpoint "not present", stereo fine; a reconnect fixed it).
///
///   idle → (Request) waiting for a safe moment → disconnecting → reconnecting → done / failed
///
/// A safe moment is no call, nothing playing and no app recording, for <see cref="QuietFor"/>: the
/// cycle cuts the sound for a few seconds. It runs at most once per connection: our own disconnect
/// doesn't count as a new connection, only a disconnect outside the cycle re-arms it. Windows gets
/// <see cref="DisconnectTimeout"/> to report the AirPods gone; after that we ask it to connect anyway.
/// </summary>
public sealed class MicRepair
{
    public static readonly TimeSpan QuietFor = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DisconnectTimeout = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan ConnectRetryAfter = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan ReconnectTimeout = TimeSpan.FromSeconds(20);
    /// <summary>After reconnecting, how long the mic may take to show up (it often lags the stereo link).</summary>
    public static readonly TimeSpan MicGrace = TimeSpan.FromSeconds(15);

    private DateTimeOffset? _safeSince, _connectedAt;
    private DateTimeOffset _stepAt;
    private string? _lastBusy;
    private bool _retried;

    public MicRepairState State { get; private set; } = MicRepairState.Idle;
    public MicRepairOutcome Outcome { get; private set; }

    /// <summary>The AirPods are deliberately offline for a moment: don't offer "Move to This PC" etc.</summary>
    public bool Busy => State is MicRepairState.Disconnecting or MicRepairState.Reconnecting;
    public bool Pending => State == MicRepairState.WaitingForSafeMoment;

    /// <summary>MicHeal found the mic missing with no hands-free driver present.</summary>
    /// <returns>A timeline note.</returns>
    public string Request()
    {
        if (State != MicRepairState.Idle)
            return $"mic repair not started: already {Describe(State)} for this connection";
        State = MicRepairState.WaitingForSafeMoment;
        Outcome = MicRepairOutcome.None;
        _safeSince = null;
        _lastBusy = null;
        return "mic repair: will reconnect the AirPods at a quiet moment (no call, nothing playing)";
    }

    /// <param name="busy">Why now is a bad moment ("in a call", "audio is playing"...), or null.</param>
    public MicRepairStep Tick(bool connected, bool hasMic, string? busy, DateTimeOffset now)
    {
        switch (State)
        {
            case MicRepairState.WaitingForSafeMoment:
                if (!connected) return Reset("mic repair cancelled: the AirPods disconnected");
                if (hasMic) return Finish(MicRepairState.Done, MicRepairOutcome.MicCameBackByItself, "mic repair not needed: the AirPods mic showed up");
                if (busy is not null)
                {
                    _safeSince = null;
                    if (busy == _lastBusy) return MicRepairStep.Nothing;
                    _lastBusy = busy;
                    return new(MicRepairCommand.None, $"mic repair waiting: {busy}");
                }
                _lastBusy = null;
                _safeSince ??= now;
                if (now - _safeSince < QuietFor) return MicRepairStep.Nothing;
                State = MicRepairState.Disconnecting;
                _stepAt = now;
                return new(MicRepairCommand.Disconnect, "mic repair: quiet moment → disconnecting the AirPods");

            case MicRepairState.Disconnecting:
                if (!connected)
                    return StartReconnect(now, $"mic repair: disconnected after {(now - _stepAt).TotalSeconds:0.0} s → connecting again");
                if (now - _stepAt >= DisconnectTimeout)
                    return StartReconnect(now, $"mic repair: Windows still shows them connected after {DisconnectTimeout.TotalSeconds:0} s → asking to connect anyway");
                return MicRepairStep.Nothing;

            case MicRepairState.Reconnecting:
                if (connected)
                {
                    _connectedAt ??= now;
                    if (hasMic) return Finish(MicRepairState.Done, MicRepairOutcome.MicBack,
                        $"mic repair: done, AirPods mic is back {(now - _stepAt).TotalSeconds:0} s after the connect request");
                    if (now - _connectedAt >= MicGrace)
                        return Finish(MicRepairState.Failed, MicRepairOutcome.StillNoMic,
                            "mic repair: reconnected, but Windows still offers no AirPods mic (re-pairing may be needed)");
                    return MicRepairStep.Nothing;
                }
                _connectedAt = null;
                if (now - _stepAt >= ReconnectTimeout)
                    return Finish(MicRepairState.Failed, MicRepairOutcome.DidNotReconnect,
                        $"mic repair failed: the AirPods didn't reconnect within {ReconnectTimeout.TotalSeconds:0} s");
                if (!_retried && now - _stepAt >= ConnectRetryAfter)
                {
                    _retried = true;
                    return new(MicRepairCommand.Connect, "mic repair: not connected yet → asking to connect once more");
                }
                return MicRepairStep.Nothing;

            case MicRepairState.Done or MicRepairState.Failed:
                // A disconnect outside the cycle: the next connection may be repaired again.
                return connected ? MicRepairStep.Nothing : Reset(null);

            default:
                return MicRepairStep.Nothing;
        }
    }

    /// <summary>Windows accepted none of the requests (0 drivers): give up for this connection.</summary>
    public string Refused(MicRepairCommand command)
    {
        bool disconnect = command == MicRepairCommand.Disconnect;
        Finish(MicRepairState.Failed, disconnect ? MicRepairOutcome.DisconnectRefused : MicRepairOutcome.ConnectRefused, null);
        return disconnect
            ? "mic repair stopped: Windows refused the disconnect request"
            : "mic repair failed: Windows refused the connect request";
    }

    public string Describe() => State switch
    {
        MicRepairState.Done or MicRepairState.Failed => $"{Describe(State)} ({Outcome})",
        _ => Describe(State),
    };

    private static string Describe(MicRepairState s) => s switch
    {
        MicRepairState.Idle => "idle",
        MicRepairState.WaitingForSafeMoment => "waiting for a quiet moment",
        MicRepairState.Disconnecting => "disconnecting",
        MicRepairState.Reconnecting => "reconnecting",
        MicRepairState.Done => "done",
        _ => "failed",
    };

    private MicRepairStep StartReconnect(DateTimeOffset now, string note)
    {
        State = MicRepairState.Reconnecting;
        _stepAt = now;
        _connectedAt = null;
        _retried = false;
        return new(MicRepairCommand.Connect, note);
    }

    private MicRepairStep Finish(MicRepairState state, MicRepairOutcome outcome, string? note)
    {
        State = state;
        Outcome = outcome;
        return new(MicRepairCommand.None, note);
    }

    private MicRepairStep Reset(string? note)
    {
        State = MicRepairState.Idle;
        Outcome = MicRepairOutcome.None;
        _safeSince = _connectedAt = null;
        return new(MicRepairCommand.None, note);
    }
}
