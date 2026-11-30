using System.Runtime.InteropServices;

namespace PodBridge.App.Platform;

/// <summary>The signed-in user's own session: input idle time and locking. Plain user32, no admin.</summary>
internal static class UserSession
{
    /// <summary>Time since the last keyboard or mouse input in this session. Zero if Windows won't
    /// say, which reads as "someone is using the PC" (so the walk-away lock holds back).</summary>
    public static TimeSpan InputIdle
    {
        get
        {
            var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
            // Both are milliseconds since boot in 32 bits; unsigned subtraction survives the 49-day wrap.
            uint idleMs = unchecked((uint)Environment.TickCount - info.dwTime);
            return TimeSpan.FromMilliseconds(idleMs);
        }
    }

    /// <summary>Shows the lock screen, like Win+L. False if Windows refused.</summary>
    public static bool Lock() => LockWorkStation();

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo plii);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();
}
