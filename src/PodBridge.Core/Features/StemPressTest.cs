namespace PodBridge.Core.Features;

/// <summary>
/// Settings → More → Experimental → "Test stem press": listens for a while and says through which channel the AirPods'
/// presses reached PodBridge, if any. That tells us which detection path works on a given PC.
/// </summary>
public sealed class StemPressTest
{
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(30);

    private DateTimeOffset? _until;
    private bool _finished;
    private int _presses;
    private MediaCommand _lastCommand;
    private DateTimeOffset _lastAt;
    private readonly HashSet<PressChannel> _lastChannels = [];
    private readonly HashSet<PressChannel> _allChannels = [];

    public bool IsRunning(DateTimeOffset now) => _until is { } u && now < u;

    /// <summary>True once a test has been started (running or finished), so there's a result to show.</summary>
    public bool HasResult => _until is not null;

    public void Start(DateTimeOffset now)
    {
        _until = now + Duration;
        _finished = false;
        _presses = 0;
        _lastChannels.Clear();
        _allChannels.Clear();
    }

    public void Stop() => _until = null;

    /// <returns>True if this is the first time the test noticed it has ended.</returns>
    public bool CheckFinished(DateTimeOffset now)
    {
        if (_until is null || _finished || now < _until) return false;
        _finished = true;
        return true;
    }

    public void Observe(MediaCommand command, PressChannel channel, DateTimeOffset at)
    {
        if (!IsRunning(at)) return;
        bool samePress = _presses > 0 && at - _lastAt < PressDeduplicator.Window && !_lastChannels.Contains(channel);
        if (!samePress)
        {
            _presses++;
            _lastChannels.Clear();
            _lastCommand = command;
        }
        _lastAt = at;
        _lastChannels.Add(channel);
        _allChannels.Add(channel);
    }

    public string Status(DateTimeOffset now)
    {
        if (_until is not { } until) return "";
        bool running = now < until;
        if (_presses == 0)
            return running
                ? $"Listening… press a stem on your AirPods now ({Math.Max(1, (int)Math.Ceiling((until - now).TotalSeconds))} s left)."
                : "Nothing reached PodBridge. Windows may pass AirPods presses only to the app that's playing, " +
                  "so the clicker can't work on this PC yet. Use Settings → Help → Copy diagnostics and send it to us.";

        string last = $"Last press: {Name(_lastCommand)}, received as {Channels(_lastChannels)}.";
        string count = _presses == 1 ? "1 press" : $"{_presses} presses";
        return running
            ? $"{last} {count} so far."
            : $"Done: {count}, received as {Channels(_allChannels)}. {last}";
    }

    public static string Name(MediaCommand c) => c switch
    {
        MediaCommand.PlayPause => "play/pause",
        MediaCommand.Play => "play",
        MediaCommand.Pause => "pause",
        MediaCommand.Next => "next track",
        MediaCommand.Previous => "previous track",
        _ => "stop",
    };

    public static string ChannelName(PressChannel c) => c == PressChannel.MediaKey ? "a media key" : "an app command";

    private static string Channels(HashSet<PressChannel> set) =>
        set.Count == 2 ? "a media key and an app command" : ChannelName(set.First());
}
