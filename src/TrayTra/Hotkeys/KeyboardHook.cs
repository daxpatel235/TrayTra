using System.ComponentModel;
using System.Runtime.InteropServices;
using Serilog;
using TrayTra.Core.Hotkeys;
using static TrayTra.Platform.NativeMethods;

namespace TrayTra.Hotkeys;

/// <summary>
/// Global keyboard shortcuts via a low-level keyboard hook (WH_KEYBOARD_LL). Unlike RegisterHotKey,
/// a hook sees key-UP events, which push-to-talk needs.
/// <para>
/// The hook runs on its own thread with its own message loop, so a busy UI thread can never make
/// typing lag, and Windows never silently removes the hook for being slow. Matching shortcuts are
/// swallowed (not passed to the focused app). <see cref="GestureChanged"/> is raised on the hook
/// thread — handlers must only post work elsewhere.
/// </para>
/// </summary>
internal sealed class KeyboardHook : IDisposable
{
    private readonly LowLevelKeyboardProc _proc; // rooted for the life of the hook
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new();
    private uint _threadId;
    private IntPtr _hook;
    private Exception? _startError;

    private volatile KeyGesture[] _gestures = Array.Empty<KeyGesture>();
    private volatile bool _resetHeld;
    private readonly HashSet<int> _held = new(); // touched only on the hook thread

    /// <summary>(index into the current gesture array, isDown, UTC time).</summary>
    public event Action<int, bool, DateTime>? GestureChanged;

    public KeyboardHook()
    {
        _proc = HookCallback;
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "TrayTra keyboard hook" };
        _thread.Start();
        _started.Wait();
        if (_startError is not null)
            throw _startError;
    }

    /// <summary>Replaces the watched shortcuts. Indices in <see cref="GestureChanged"/> refer to this array.</summary>
    public void SetGestures(KeyGesture[] gestures)
    {
        _gestures = gestures;
        _resetHeld = true;
    }

    private void ThreadMain()
    {
        _threadId = GetCurrentThreadId();
        _hook = SetWindowsHookExW(WH_KEYBOARD_LL, Marshal.GetFunctionPointerForDelegate(_proc), GetModuleHandleW(null), 0);
        if (_hook == IntPtr.Zero)
            _startError = new Win32Exception(Marshal.GetLastWin32Error(), "Could not install the keyboard hook.");
        _started.Set();
        if (_hook == IntPtr.Zero)
            return;

        // A hook thread only needs to pump messages; Windows calls HookCallback from inside GetMessage.
        while (GetMessageW(out _, IntPtr.Zero, 0, 0) > 0) { }

        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && Handle((int)wParam, Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam)))
                return 1; // swallow
        }
        catch (Exception ex)
        {
            // Never let an exception escape into user32.
            Log.Error(ex, "Keyboard hook callback failed");
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <returns>true when the key event belongs to one of our shortcuts and must be swallowed.</returns>
    private bool Handle(int message, KBDLLHOOKSTRUCT k)
    {
        // Injected input (LLKHF_INJECTED) is deliberately accepted: Stream Deck buttons, AutoHotkey
        // remaps and keyboard-vendor macro keys all send it, and users expect those to work.

        if (_resetHeld)
        {
            _held.Clear();
            _resetHeld = false;
        }

        var gestures = _gestures;
        int vk = (int)k.vkCode;
        bool down = message is WM_KEYDOWN or WM_SYSKEYDOWN;
        bool up = message is WM_KEYUP or WM_SYSKEYUP;

        // Diagnostics for shortcut problems. PRIVACY: only keys that are the main key of a TrayTra
        // shortcut are ever logged — never the user's ordinary typing.
        if (Log.IsEnabled(Serilog.Events.LogEventLevel.Verbose) && Array.Exists(gestures, g => g.VirtualKey == vk))
            Log.Verbose("Shortcut key vk=0x{Vk:X2} msg=0x{Msg:X4} flags=0x{Flags:X2} t={Time} mods={Mods}",
                vk, message, k.flags, k.time, CurrentModifiers());

        if (down)
        {
            // Read modifier state at the moment the main key goes down. GetAsyncKeyState is reliable
            // here and, unlike tracking modifier events ourselves, can't get stuck after Ctrl+Alt+Del.
            var mods = CurrentModifiers();
            for (int i = 0; i < gestures.Length; i++)
            {
                if (gestures[i].VirtualKey != vk || gestures[i].Modifiers != mods)
                    continue;
                if (_held.Add(i))
                    GestureChanged?.Invoke(i, true, DateTime.UtcNow);
                return true; // also swallows auto-repeat
            }
            return false;
        }

        if (up)
        {
            bool swallowed = false;
            foreach (int i in _held.ToArray())
            {
                if (i < gestures.Length && gestures[i].VirtualKey == vk)
                {
                    _held.Remove(i);
                    GestureChanged?.Invoke(i, false, DateTime.UtcNow);
                    swallowed = true;
                }
            }
            return swallowed;
        }
        return false;
    }

    private static KeyModifiers CurrentModifiers()
    {
        static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
        var m = KeyModifiers.None;
        if (Down(VK_CONTROL)) m |= KeyModifiers.Ctrl;
        if (Down(VK_MENU)) m |= KeyModifiers.Alt;
        if (Down(VK_SHIFT)) m |= KeyModifiers.Shift;
        if (Down(VK_LWIN) || Down(VK_RWIN)) m |= KeyModifiers.Win;
        return m;
    }

    public void Dispose()
    {
        if (_threadId != 0)
            PostThreadMessageW(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(TimeSpan.FromSeconds(2));
        _started.Dispose();
    }
}
