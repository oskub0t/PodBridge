using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using PodBridge.Core.Features;

namespace PodBridge.App.Platform;

/// <summary>A media command that reached PodBridge. <paramref name="Swallowed"/>: the keyboard hook
/// held it back from Windows (only ever on the media-key channel).</summary>
internal sealed record MediaPress(MediaCommand Command, PressChannel Channel, bool Swallowed, string Detail);

/// <summary>
/// Experimental: listens for media commands (AirPods stem presses arrive over Bluetooth AVRCP)
/// through the two channels a standard user may watch, so we can learn which one Windows uses:
///
///  1. a low-level keyboard hook (WH_KEYBOARD_LL) for VK_MEDIA_* keys. It runs on its own thread
///     with its own message loop, so a busy UI thread never delays anyone's typing; the callback
///     only reads a flag and posts to the UI thread. It can hold a key back (<see cref="Swallow"/>).
///  2. the shell hook (RegisterShellHookWindow → HSHELL_APPCOMMAND): WM_APPCOMMANDs that no window
///     handled. Notification only: it can't hold the command back.
///
/// Neither needs administrator rights. Both are installed only while the feature (or the stem
/// press test) is on, and removed in <see cref="Dispose"/>.
/// </summary>
internal sealed class MediaPressListener : IDisposable
{
    private readonly Dispatcher _ui;
    private readonly LowLevelKeyboardProc _proc; // kept alive: the hook calls it from native code
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hook;
    private readonly bool[] _swallowedDown = new bool[4]; // per VK_MEDIA_*: hide the key-up too
    private HwndSource? _shellWindow;
    private int _shellMessage;

    /// <summary>Hold media keys back from Windows (set by the UI thread, read by the hook thread).</summary>
    public volatile bool Swallow;

    /// <summary>Raised on the UI thread.</summary>
    public event Action<MediaPress>? Pressed;

    public string KeyHookState { get; private set; } = "not installed";
    public string ShellHookState { get; private set; } = "not registered";

    public MediaPressListener(Dispatcher ui)
    {
        _ui = ui;
        _proc = HookProc;
        StartKeyHook();
        StartShellHook();
    }

    // ---------------- 1. Low-level keyboard hook ----------------

    private void StartKeyHook()
    {
        // Not disposed: if the wait times out, the hook thread may still Set() it later.
        var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0); // create the message queue before anyone posts to it
            _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
            KeyHookState = _hook != IntPtr.Zero ? "installed" : $"failed (error {Marshal.GetLastWin32Error()})";
            ready.Set();
            if (_hook == IntPtr.Zero) return;
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        })
        { IsBackground = true, Name = "PodBridge media keys" };
        _thread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));
    }

    private IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            int vk = Marshal.ReadInt32(lParam); // KBDLLHOOKSTRUCT.vkCode
            if (vk is >= PresentationClicker.VkMediaNext and <= PresentationClicker.VkMediaPlayPause)
            {
                int i = vk - PresentationClicker.VkMediaNext;
                int msg = (int)wParam;
                bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
                bool swallow;
                if (down)
                {
                    swallow = Swallow;
                    _swallowedDown[i] = swallow;
                    int flags = Marshal.ReadInt32(lParam, 8); // KBDLLHOOKSTRUCT.flags
                    int scan = Marshal.ReadInt32(lParam, 4);
                    string detail = $"VK 0x{vk:X2}, scan 0x{scan:X2}{((flags & LLKHF_INJECTED) != 0 ? ", injected" : "")}";
                    var command = PresentationClicker.FromVirtualKey(vk)!.Value;
                    _ui.BeginInvoke(() => Pressed?.Invoke(new MediaPress(command, PressChannel.MediaKey, swallow, detail)));
                }
                else
                {
                    swallow = _swallowedDown[i];
                    _swallowedDown[i] = false;
                }
                if (swallow) return 1;
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    // ---------------- 2. Shell hook: unhandled WM_APPCOMMAND ----------------

    private void StartShellHook()
    {
        _shellMessage = RegisterWindowMessage("SHELLHOOK");
        // A hidden top-level window: message-only windows can't register as shell hook windows.
        _shellWindow = new HwndSource(new HwndSourceParameters("PodBridge media commands")
        {
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, never shown
            ExtendedWindowStyle = 0x80,               // WS_EX_TOOLWINDOW
            Width = 0,
            Height = 0,
        });
        _shellWindow.AddHook(ShellProc);
        ShellHookState = RegisterShellHookWindow(_shellWindow.Handle) ? "registered" : $"failed (error {Marshal.GetLastWin32Error()})";
    }

    private IntPtr ShellProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != _shellMessage || _shellMessage == 0 || (wParam.ToInt64() & 0x7FFF) != HSHELL_APPCOMMAND) return IntPtr.Zero;
        int hi = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
        int cmd = hi & ~FAPPCOMMAND_MASK;
        if (PresentationClicker.FromAppCommand(cmd) is not { } command) return IntPtr.Zero;
        string device = (hi & FAPPCOMMAND_MASK) switch
        {
            FAPPCOMMAND_KEY => "keyboard",
            FAPPCOMMAND_MOUSE => "mouse",
            FAPPCOMMAND_OEM => "other device",
            _ => "unknown device",
        };
        Pressed?.Invoke(new MediaPress(command, PressChannel.AppCommand, false, $"APPCOMMAND {cmd}, from {device}"));
        return IntPtr.Zero;
    }

    // ---------------- Sending the slide key ----------------

    /// <summary>Presses and releases a key (arrow keys are "extended" keys). False if Windows refused,
    /// e.g. the app in front runs as administrator (UIPI).</summary>
    public static bool SendKey(int vk)
    {
        ushort scan = (ushort)MapVirtualKey((uint)vk, 0);
        var inputs = new INPUT[]
        {
            Key(vk, scan, KEYEVENTF_EXTENDEDKEY),
            Key(vk, scan, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP),
        };
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) == inputs.Length;
    }

    private static INPUT Key(int vk, ushort scan, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion { ki = new KEYBDINPUT { wVk = (ushort)vk, wScan = scan, dwFlags = flags } },
    };

    public void Dispose()
    {
        if (_thread is not null)
        {
            if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _thread.Join(TimeSpan.FromSeconds(1));
            _thread = null;
        }
        if (_shellWindow is not null)
        {
            DeregisterShellHookWindow(_shellWindow.Handle);
            _shellWindow.RemoveHook(ShellProc);
            _shellWindow.Dispose();
            _shellWindow = null;
        }
        KeyHookState = "not installed";
        ShellHookState = "not registered";
    }

    // ---------------- Win32 ----------------

    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104, WM_QUIT = 0x12;
    private const int LLKHF_INJECTED = 0x10;
    private const int HSHELL_APPCOMMAND = 12;
    private const int FAPPCOMMAND_MASK = 0xF000, FAPPCOMMAND_KEY = 0, FAPPCOMMAND_MOUSE = 0x8000, FAPPCOMMAND_OEM = 0x1000;
    private const int INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x1, KEYEVENTF_KEYUP = 0x2;

    private delegate IntPtr LowLevelKeyboardProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public int message;
        public IntPtr wParam, lParam;
        public int time;
        public int x, y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public int type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi; // largest member: sizes the union like the native one
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int id, LowLevelKeyboardProc proc, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint threadId, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterShellHookWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool DeregisterShellHookWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);
}
