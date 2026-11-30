using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using PodBridge.App.Interop;
using PodBridge.Core.Audio;

namespace PodBridge.App.Platform;

/// <summary>
/// Which processes have an audio session on a capture endpoint (IAudioSessionManager2), i.e. which
/// apps are recording from the AirPods mic. No admin. Call from the UI (STA) thread.
/// </summary>
internal sealed class MicSessions
{
    private static readonly Guid IidSessionManager2 = typeof(IAudioSessionManager2).GUID;
    private readonly IMMDeviceEnumerator _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _self = Environment.ProcessId;

    /// <param name="activeOnly">Only sessions with a running stream (the ones that hold the
    /// hands-free link up). False also lists inactive and expired ones, for diagnostics.</param>
    public IReadOnlyList<(MicHolder Holder, AudioSessionState State)> List(string endpointId, bool activeOnly)
    {
        var list = new List<(MicHolder, AudioSessionState)>();
        object? mgrObj = null;
        IAudioSessionEnumerator? sessions = null;
        try
        {
            if (_enumerator.GetDevice(endpointId, out var dev) != 0) return list;
            var iid = IidSessionManager2;
            if (dev.Activate(ref iid, Clsctx.All, IntPtr.Zero, out mgrObj) != 0) return list;
            if (((IAudioSessionManager2)mgrObj).GetSessionEnumerator(out sessions) != 0) return list;
            sessions.GetCount(out int n);
            for (int i = 0; i < n; i++)
            {
                if (sessions.GetSession(i, out var s) != 0 || s is null) continue;
                try
                {
                    if (s.GetState(out var state) != 0) continue;
                    if (activeOnly && state != AudioSessionState.Active) continue;
                    s.GetProcessId(out uint pid); // multi-process sessions report a success code, pid may be 0
                    if (pid == 0 || pid == _self) continue;
                    list.Add((Describe(pid), state));
                }
                finally { Marshal.ReleaseComObject(s); }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            Log.Write($"Mic sessions unavailable: {ex.Message}");
        }
        finally
        {
            if (sessions is not null) Marshal.ReleaseComObject(sessions);
            if (mgrObj is not null) Marshal.ReleaseComObject(mgrObj);
        }
        return list;
    }

    private MicHolder Describe(uint pid)
    {
        var path = ProcessInfo.ImagePath(pid);
        string name;
        if (path is null)
        {
            try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { name = $"process {pid}"; }
            return new MicHolder((int)pid, name, name);
        }
        if (!_names.TryGetValue(path, out var cached))
        {
            try { cached = FileVersionInfo.GetVersionInfo(path).FileDescription; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { cached = null; }
            if (string.IsNullOrWhiteSpace(cached)) cached = Path.GetFileNameWithoutExtension(path);
            _names[path] = cached = cached.Trim();
        }
        return new MicHolder((int)pid, cached, path);
    }
}
