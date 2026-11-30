namespace PodBridge.Core.Features;

/// <summary>A media command as Windows hands it to desktop apps (from AirPods: Bluetooth AVRCP).</summary>
public enum MediaCommand { PlayPause, Play, Pause, Next, Previous, Stop }

/// <summary>How a stem press reached PodBridge.</summary>
public enum PressChannel
{
    /// <summary>A media virtual key (VK_MEDIA_*) seen by the low-level keyboard hook.</summary>
    MediaKey,
    /// <summary>WM_APPCOMMAND that no window handled, seen through the shell hook (HSHELL_APPCOMMAND).</summary>
    AppCommand,
}

public enum SlideAction { None, NextSlide, PreviousSlide }

/// <summary>What is in front right now. <paramref name="ProcessName"/> without ".exe", any case.</summary>
public sealed record ForegroundInfo(string? ClassName, string? ProcessName, bool FullScreen);

/// <summary>
/// Experimental "AirPods as presentation clicker". AirPods send play/pause (one press), next track
/// (two presses) and previous track (three presses). While a slide show is in front, those become
/// next / next / previous slide; otherwise PodBridge leaves them alone.
/// </summary>
public static class PresentationClicker
{
    // Virtual-key codes (winuser.h).
    public const int VkMediaNext = 0xB0, VkMediaPrev = 0xB1, VkMediaStop = 0xB2, VkMediaPlayPause = 0xB3;
    public const int VkRight = 0x27, VkLeft = 0x25;

    // APPCOMMAND_* values (winuser.h).
    private const int AppCmdNext = 11, AppCmdPrev = 12, AppCmdStop = 13, AppCmdPlayPause = 14,
                      AppCmdPlay = 46, AppCmdPause = 47;

    public static MediaCommand? FromVirtualKey(int vk) => vk switch
    {
        VkMediaPlayPause => MediaCommand.PlayPause,
        VkMediaNext => MediaCommand.Next,
        VkMediaPrev => MediaCommand.Previous,
        VkMediaStop => MediaCommand.Stop,
        _ => null,
    };

    /// <param name="appCommand">GET_APPCOMMAND_LPARAM: the command without the device bits.</param>
    public static MediaCommand? FromAppCommand(int appCommand) => appCommand switch
    {
        AppCmdPlayPause => MediaCommand.PlayPause,
        AppCmdPlay => MediaCommand.Play,
        AppCmdPause => MediaCommand.Pause,
        AppCmdNext => MediaCommand.Next,
        AppCmdPrev => MediaCommand.Previous,
        AppCmdStop => MediaCommand.Stop,
        _ => null,
    };

    /// <summary>
    /// One press (play/pause; AVRCP may also send play or pause separately) and two presses (next)
    /// go forward, three presses (previous) go back. Stop isn't a stem gesture: left alone.
    /// </summary>
    public static SlideAction ActionFor(MediaCommand command) => command switch
    {
        MediaCommand.PlayPause or MediaCommand.Play or MediaCommand.Pause or MediaCommand.Next => SlideAction.NextSlide,
        MediaCommand.Previous => SlideAction.PreviousSlide,
        _ => SlideAction.None,
    };

    /// <summary>The key sent to the slide show instead of the media command.</summary>
    public static int KeyFor(SlideAction action) => action switch
    {
        SlideAction.NextSlide => VkRight,
        SlideAction.PreviousSlide => VkLeft,
        _ => 0,
    };

    /// <summary>
    /// Is a slide show in front? Deliberately narrow: PowerPoint's slide show window
    /// (<c>screenClass</c>) and presenter view (<c>PodiumParent</c>), and LibreOffice only when full
    /// screen. There is no generic "any full-screen app" rule: a full-screen video or game would lose
    /// its play/pause, which is worse than a clicker that does nothing.
    /// </summary>
    public static bool IsSlideShow(ForegroundInfo? w)
    {
        if (w is null) return false;
        string process = (w.ProcessName ?? "").Trim();
        if (process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) process = process[..^4];
        string cls = w.ClassName ?? "";

        if (process.Equals("POWERPNT", StringComparison.OrdinalIgnoreCase))
            return cls is "screenClass" or "PodiumParent";
        // LibreOffice Impress presents in a full-screen frame; its editor isn't full screen.
        if (process.Equals("soffice.bin", StringComparison.OrdinalIgnoreCase) ||
            process.Equals("soffice", StringComparison.OrdinalIgnoreCase))
            return w.FullScreen;
        return false;
    }

    /// <summary>A short name for the timeline, e.g. "PowerPoint slide show".</summary>
    public static string Describe(ForegroundInfo? w) => w switch
    {
        null => "nothing",
        { ClassName: "screenClass" } when IsSlideShow(w) => "PowerPoint slide show",
        { ClassName: "PodiumParent" } when IsSlideShow(w) => "PowerPoint presenter view",
        _ when IsSlideShow(w) => "LibreOffice slide show",
        _ => $"{w.ProcessName ?? "?"} ({w.ClassName ?? "?"}{(w.FullScreen ? ", full screen" : "")})",
    };
}

/// <summary>
/// The same press can reach PodBridge twice: as a media key, and then (if nothing swallowed it and
/// no window handled it) as an app command. Within a short window, a press on a different channel
/// with the same command is that echo. Presses on the same channel always count: AirPods turn
/// quick presses into one double/triple-press command themselves.
/// </summary>
public sealed class PressDeduplicator
{
    public static readonly TimeSpan Window = TimeSpan.FromMilliseconds(400);
    private (MediaCommand Command, PressChannel Channel, DateTimeOffset At)? _last;

    /// <returns>True if this is a new press; false if it's the echo of the previous one.</returns>
    public bool IsNew(MediaCommand command, PressChannel channel, DateTimeOffset at)
    {
        bool echo = _last is { } l && l.Channel != channel && Same(l.Command, command) && at - l.At < Window && at >= l.At;
        if (!echo) _last = (command, channel, at);
        return !echo;
    }

    // Play/pause can be translated between the toggle and the separate commands on the way.
    private static bool Same(MediaCommand a, MediaCommand b) =>
        a == b || (IsPlayish(a) && IsPlayish(b));

    private static bool IsPlayish(MediaCommand c) => c is MediaCommand.PlayPause or MediaCommand.Play or MediaCommand.Pause;
}
