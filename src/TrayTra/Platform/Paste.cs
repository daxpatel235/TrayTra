using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using Serilog;
using static TrayTra.Platform.NativeMethods;

namespace TrayTra.Platform;

/// <summary>
/// "Paste into the active window" on Windows: the text goes on the clipboard, Ctrl+V is sent to the
/// app that was in front when the recording started, then the user's previous clipboard is put back.
/// <list type="bullet">
/// <item>Only into the same window: if another app is in front by then, nothing is typed (the text
/// stays on the clipboard). If TrayTra itself took the focus (the tray menu was used to stop), the
/// window gets it back first.</item>
/// <item>Waits until Ctrl/Alt/Shift/Win are released, so Ctrl+V never turns into another shortcut.</item>
/// <item>Windows blocks typed keys into apps running as administrator; that can't be detected.</item>
/// </list>
/// </summary>
internal static class Paste
{
    private static readonly int OwnProcessId = Environment.ProcessId;

    /// <summary>The window in front now (call when a recording starts).</summary>
    public static IntPtr CaptureTarget()
    {
        var hwnd = GetForegroundWindow();
        return IsOwnWindow(hwnd) ? IntPtr.Zero : hwnd;
    }

    public enum Outcome { Pasted, WindowChanged, NoTarget, Failed }

    /// <summary>Types <paramref name="text"/> into <paramref name="target"/>. UI thread.</summary>
    /// <param name="keepOnClipboard">Leave the text on the clipboard instead of restoring what was there.</param>
    public static async Task<Outcome> IntoAsync(IntPtr target, string text, bool keepOnClipboard)
    {
        if (target == IntPtr.Zero || !IsWindow(target))
        {
            SetClipboardText(text);
            return Outcome.NoTarget;
        }

        var front = GetForegroundWindow();
        if (front != target && IsOwnWindow(front) && !IsWindowVisible(front))
        {
            // The tray menu (TrayTra's hidden window) took the focus: give it back.
            SetForegroundWindow(target);
            await Task.Delay(60);
            front = GetForegroundWindow();
        }
        if (front != target)
        {
            Log.Information("Paste: {Target} was in front at the start, {Front} now", Describe(target), Describe(front));
            SetClipboardText(text);
            return Outcome.WindowChanged;
        }

        var previous = keepOnClipboard ? null : ClipboardSnapshot.Take();
        if (!SetClipboardText(text))
            return Outcome.Failed;

        // Ctrl+V while the user still holds Alt (say, from Ctrl+Alt+M) would be Ctrl+Alt+V.
        var wait = Stopwatch.StartNew();
        while (ModifiersDown() && wait.ElapsedMilliseconds < 2000)
            await Task.Delay(25);

        if (GetForegroundWindow() != target)
            return Outcome.WindowChanged; // the text stays on the clipboard

        if (!SendCtrlV())
        {
            Log.Warning("SendInput failed ({Error})", Marshal.GetLastWin32Error());
            return Outcome.Failed;
        }

        if (previous is not null)
        {
            // The app reads the clipboard when it handles Ctrl+V; give it time before restoring.
            await Task.Delay(500);
            previous.Restore();
        }
        return Outcome.Pasted;
    }

    /// <summary>"window 0x1234 (notepad)" for the log; never the window title, which can be private.</summary>
    private static string Describe(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return "no window";
        GetWindowThreadProcessId(hwnd, out uint pid);
        string name;
        try { name = Process.GetProcessById((int)pid).ProcessName; }
        catch (ArgumentException) { name = "?"; }
        return $"window 0x{hwnd:X} ({name}{(pid == OwnProcessId ? ", TrayTra" : "")}{(IsWindowVisible(hwnd) ? "" : ", hidden")})";
    }

    private static bool IsOwnWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == OwnProcessId;
    }

    private static bool ModifiersDown() =>
        new[] { VK_CONTROL, VK_MENU, VK_SHIFT, VK_LWIN, VK_RWIN }.Any(vk => (GetAsyncKeyState(vk) & 0x8000) != 0);

    private static bool SendCtrlV()
    {
        static INPUT Key(ushort vk, bool up) => new()
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? KEYEVENTF_KEYUP : 0 } },
        };
        var inputs = new[] { Key(VK_CONTROL, false), Key(VK_V, false), Key(VK_V, true), Key(VK_CONTROL, true) };
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) == inputs.Length;
    }

    /// <summary>The clipboard can be briefly locked by another app; retries a few times.</summary>
    public static bool SetClipboardText(string text)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch (COMException)
            {
                Thread.Sleep(40);
            }
        }
        Log.Warning("Clipboard busy; text not copied");
        return false;
    }

    /// <summary>The usual clipboard formats, so pasting a transcript doesn't throw away what was copied.</summary>
    private sealed class ClipboardSnapshot
    {
        private static readonly string[] Formats =
        {
            DataFormats.UnicodeText, DataFormats.Text, DataFormats.Rtf, DataFormats.Html,
            DataFormats.FileDrop, DataFormats.Bitmap, DataFormats.CommaSeparatedValue,
        };

        private readonly DataObject? _data;
        private readonly bool _restore;

        /// <param name="data">What to put back; null = the clipboard was empty.</param>
        /// <param name="restore">False when the clipboard held only formats that can't be copied: the
        /// transcript is then left on it rather than emptying it.</param>
        private ClipboardSnapshot(DataObject? data, bool restore = true) => (_data, _restore) = (data, restore);

        public static ClipboardSnapshot Take()
        {
            try
            {
                var source = Clipboard.GetDataObject();
                if (source is null || source.GetFormats(autoConvert: false).Length == 0)
                    return new ClipboardSnapshot(null);
                var copy = new DataObject();
                bool any = false;
                foreach (var f in Formats)
                {
                    if (!source.GetDataPresent(f, autoConvert: false))
                        continue;
                    try
                    {
                        if (source.GetData(f, autoConvert: false) is { } value)
                        {
                            copy.SetData(f, value);
                            any = true;
                        }
                    }
                    catch (Exception ex) when (ex is COMException or OutOfMemoryException or ExternalException)
                    {
                        Log.Debug(ex, "Clipboard format {Format} not kept", f);
                    }
                }
                return any ? new ClipboardSnapshot(copy) : new ClipboardSnapshot(null, restore: false);
            }
            catch (Exception ex) when (ex is COMException or ExternalException)
            {
                Log.Debug(ex, "Could not read the clipboard");
                return new ClipboardSnapshot(null, restore: false);
            }
        }

        public void Restore()
        {
            if (!_restore)
                return;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    if (_data is null)
                        Clipboard.Clear();
                    else
                        Clipboard.SetDataObject(_data, copy: true);
                    return;
                }
                catch (COMException)
                {
                    Thread.Sleep(40);
                }
            }
            Log.Warning("Clipboard busy; previous clipboard not restored");
        }
    }
}
