using System.IO;
using PodBridge.Core.Battery;

namespace PodBridge.App.Platform;

/// <summary>
/// A week of battery readings in <c>%LOCALAPPDATA%\PodBridge\battery-history.json</c> (per user,
/// local only, tens of KB). Written to a temporary file first and then swapped in, so a crash or a
/// full disk never leaves half a file; a damaged file costs the history, never the app.
/// </summary>
internal static class BatteryHistoryStore
{
    private static readonly string File_ =
        Path.Combine(Path.GetDirectoryName(AppPaths.LogFile)!, "battery-history.json");

    public static BatteryHistory Load()
    {
        try
        {
            if (!File.Exists(File_)) return new BatteryHistory();
            var h = BatteryHistory.FromJson(File.ReadAllText(File_), DateTimeOffset.Now, out var problem);
            if (problem is not null) Log.Write($"Battery history: {problem}; kept {h.Samples.Count} readings");
            return h;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Battery history unreadable, starting fresh: {ex.Message}");
            return new BatteryHistory();
        }
    }

    public static void Save(BatteryHistory h)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
            var tmp = File_ + ".tmp";
            File.WriteAllText(tmp, h.ToJson());
            File.Move(tmp, File_, overwrite: true);
            h.MarkSaved();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Couldn't save battery history: {ex.Message}");
        }
    }
}
