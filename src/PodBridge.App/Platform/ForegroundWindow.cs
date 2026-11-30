using System.Runtime.InteropServices;
using System.Text;
using PodBridge.Core.Features;

namespace PodBridge.App.Platform;

/// <summary>
/// What's in front: window class, process name and whether it covers its whole monitor. Only cheap
/// calls that never wait on the other app (no GetWindowText, which sends it a message). Also watches
/// foreground changes (SetWinEventHook, out of context: no admin, no DLL injection) so the clicker
/// knows the moment a slide show comes to the front.
/// </summary>
internal sealed class ForegroundWindow : IDisposable
{
    private static readonly Dictionary<uint, string?> ProcessNames = [];
    private readonly WinEventProc _proc; // kept alive while the hook is set
    private IntPtr _hook;

    /// <summary>Raised on the thread that created this object (the UI thread).</summary>
    public event Action? Changed;

    public ForegroundWindow()
    {
        _proc = (_, _, _, _, _, _, _) => Changed?.Invoke();
        _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _proc, 0, 0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    public static ForegroundInfo? Read()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return null;

        var cls = new StringBuilder(256);
        string? className = GetClassName(hwnd, cls, cls.Capacity) > 0 ? cls.ToString() : null;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (!ProcessNames.TryGetValue(pid, out var process))
        {
            try { process = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; }
            catch (Exception) { process = null; }
            if (ProcessNames.Count > 256) ProcessNames.Clear(); // pids get reused; keep it small
            ProcessNames[pid] = process;
        }

        return new ForegroundInfo(className, process, IsFullScreen(hwnd, className));
    }

    private static bool IsFullScreen(IntPtr hwnd, string? className)
    {
        if (className is "Progman" or "WorkerW") return false; // the desktop always covers the screen
        if (!GetWindowRect(hwnd, out var r)) return false;
        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return false;
        var m = info.rcMonitor;
        return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;
    }

    public void Dispose()
    {
        if (_hook == IntPtr.Zero) return;
        UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
    }

    // ---------------- Win32 ----------------

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000, WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    private delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint thread, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);
}
