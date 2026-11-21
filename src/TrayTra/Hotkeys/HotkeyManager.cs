using System.Windows.Threading;
using Serilog;
using TrayTra.Core.Hotkeys;
using TrayTra.Core.Settings;
using static TrayTra.Platform.NativeMethods;

namespace TrayTra.Hotkeys;

public enum HotkeyAction { Mic, Device, Both, PauseResume, Cancel, OpenLastTranscript, PauseAllShortcuts }

/// <summary>
/// Owns the keyboard hook, maps settings to shortcuts, reports conflicts and implements
/// "Pause All Shortcuts". Events are raised on the UI thread.
/// </summary>
internal sealed class HotkeyManager : IDisposable
{
    private readonly KeyboardHook _hook;
    private readonly Dispatcher _dispatcher;
    private HotkeyAction[] _actions = Array.Empty<HotkeyAction>();
    private Dictionary<HotkeyAction, KeyGesture> _all = new();

    public HotkeyManager(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _hook = new KeyboardHook();
        _hook.GestureChanged += OnGestureChanged;
    }

    /// <summary>(action, isDown, UTC time) — on the UI thread.</summary>
    public event Action<HotkeyAction, bool, DateTime>? ActionChanged;

    public bool Paused { get; private set; }

    /// <summary>Display text for menus, e.g. "Ctrl+Alt+M" (empty if unset/invalid).</summary>
    public string GestureText(HotkeyAction action) => _all.TryGetValue(action, out var g) ? g.ToString() : "";

    /// <summary>
    /// Applies shortcuts from settings. Returns human-readable problems (invalid, duplicate, or
    /// already registered by another app) for the caller to show.
    /// </summary>
    public IReadOnlyList<string> Apply(ShortcutSettings s, bool paused)
    {
        var problems = new List<string>();
        var map = new Dictionary<HotkeyAction, KeyGesture>();

        void Add(HotkeyAction action, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return; // shortcut deliberately disabled
            if (!KeyGesture.TryParse(text, out var g))
            {
                problems.Add($"\"{text}\" ({action}) is not a valid shortcut.");
                return;
            }
            var clash = map.FirstOrDefault(kv => kv.Value == g.Value);
            if (map.ContainsValue(g.Value))
            {
                problems.Add($"{g} is assigned to both {clash.Key} and {action}; only {clash.Key} will work.");
                return;
            }
            map[action] = g.Value;
        }

        Add(HotkeyAction.Mic, s.Mic);
        Add(HotkeyAction.Device, s.Device);
        Add(HotkeyAction.Both, s.Both);
        Add(HotkeyAction.PauseResume, s.PauseResume);
        Add(HotkeyAction.Cancel, s.Cancel);
        Add(HotkeyAction.OpenLastTranscript, s.OpenLastTranscript);
        Add(HotkeyAction.PauseAllShortcuts, s.PauseAllShortcuts);

        foreach (var (action, g) in map)
            if (IsRegisteredByAnotherApp(g))
                problems.Add($"{g} ({action}) is also registered by another app. TrayTra will take it while running.");

        _all = map;
        SetPaused(paused);
        foreach (var p in problems)
            Log.Warning("Shortcut problem: {Problem}", p);
        return problems;
    }

    /// <summary>
    /// Temporarily turns every shortcut off (not saved) — used while the Settings window's key
    /// recorder has focus, so pressing a shortcut there doesn't trigger it.
    /// </summary>
    public void Suspend(bool suspended)
    {
        if (_suspended == suspended)
            return;
        _suspended = suspended;
        SetPaused(Paused);
    }

    private bool _suspended;

    /// <summary>When paused, only the "Pause All Shortcuts" shortcut stays active (to un-pause).</summary>
    public void SetPaused(bool paused)
    {
        Paused = paused;
        var active = _all.Where(kv => !_suspended && (!paused || kv.Key == HotkeyAction.PauseAllShortcuts)).ToArray();
        _actions = active.Select(kv => kv.Key).ToArray();
        _hook.SetGestures(active.Select(kv => kv.Value).ToArray());
        Log.Information("Shortcuts {State}: {List}", paused ? "paused" : "active",
            string.Join(", ", active.Select(kv => $"{kv.Key}={kv.Value}")));
    }

    private void OnGestureChanged(int index, bool down, DateTime at)
    {
        var actions = _actions;
        if (index >= actions.Length)
            return;
        var action = actions[index];
        _dispatcher.BeginInvoke(() => ActionChanged?.Invoke(action, down, at));
    }

    /// <summary>
    /// Probes with RegisterHotKey: if Windows refuses, another app already owns the combination.
    /// (The hook sees keys first, so TrayTra still gets them — the user should know, though.)
    /// </summary>
    private static bool IsRegisteredByAnotherApp(KeyGesture g)
    {
        uint mods = MOD_NOREPEAT;
        if (g.Modifiers.HasFlag(KeyModifiers.Ctrl)) mods |= MOD_CONTROL;
        if (g.Modifiers.HasFlag(KeyModifiers.Alt)) mods |= MOD_ALT;
        if (g.Modifiers.HasFlag(KeyModifiers.Shift)) mods |= MOD_SHIFT;
        if (g.Modifiers.HasFlag(KeyModifiers.Win)) mods |= MOD_WIN;

        const int probeId = 0x7A11;
        if (RegisterHotKey(IntPtr.Zero, probeId, mods, (uint)g.VirtualKey))
        {
            UnregisterHotKey(IntPtr.Zero, probeId);
            return false;
        }
        return true;
    }

    public void Dispose() => _hook.Dispose();
}
