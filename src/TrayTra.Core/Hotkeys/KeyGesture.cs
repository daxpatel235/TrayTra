using System.Diagnostics.CodeAnalysis;

namespace TrayTra.Core.Hotkeys;

[Flags]
public enum KeyModifiers
{
    None = 0,
    Ctrl = 1,
    Alt = 2,
    Shift = 4,
    Win = 8,
}

/// <summary>
/// A global shortcut such as "Ctrl+Alt+M": a set of modifiers plus one Win32 virtual-key code.
/// The string form is what settings.json stores.
/// </summary>
public readonly record struct KeyGesture(KeyModifiers Modifiers, int VirtualKey)
{
    private static readonly Dictionary<string, int> NameToVk = BuildNameTable();
    private static readonly Dictionary<int, string> VkToName = NameToVk
        .GroupBy(kv => kv.Value)
        .ToDictionary(g => g.Key, g => g.First().Key);

    /// <summary>Parses "Ctrl+Alt+M". Modifier order and case don't matter. Requires at least one modifier
    /// unless the key is F13–F24 (keys nobody types by accident).</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out KeyGesture? gesture)
    {
        gesture = null;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var mods = KeyModifiers.None;
        int? vk = null;
        foreach (var part in text.Split('+', StringSplitOptions.TrimEntries))
        {
            if (part.Length == 0)
                return false; // "Ctrl++" or "Ctrl+" — use "=" for the +/= key
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= KeyModifiers.Ctrl; continue;
                case "alt": mods |= KeyModifiers.Alt; continue;
                case "shift": mods |= KeyModifiers.Shift; continue;
                case "win" or "windows" or "meta": mods |= KeyModifiers.Win; continue;
            }
            if (vk is not null || !NameToVk.TryGetValue(part.ToUpperInvariant(), out int code))
                return false; // two non-modifier keys, or unknown key name
            vk = code;
        }

        if (vk is null)
            return false;
        bool isHighFunctionKey = vk >= 0x7C && vk <= 0x87; // F13–F24
        if (mods == KeyModifiers.None && !isHighFunctionKey)
            return false;

        gesture = new KeyGesture(mods, vk.Value);
        return true;
    }

    public override string ToString() => string.Join('+', [.. ModifierNames(Modifiers), KeyName(VirtualKey)]);

    /// <summary>"Ctrl", "Alt", "Shift", "Win" for the set flags, in that order.</summary>
    public static IEnumerable<string> ModifierNames(KeyModifiers modifiers)
    {
        if (modifiers.HasFlag(KeyModifiers.Ctrl)) yield return "Ctrl";
        if (modifiers.HasFlag(KeyModifiers.Alt)) yield return "Alt";
        if (modifiers.HasFlag(KeyModifiers.Shift)) yield return "Shift";
        if (modifiers.HasFlag(KeyModifiers.Win)) yield return "Win";
    }

    /// <summary>Display name of a virtual key ("M", "F12", "Space"…), or "0xNN" for keys TrayTra can't use.</summary>
    public static string KeyName(int virtualKey) => VkToName.TryGetValue(virtualKey, out var n) ? n : $"0x{virtualKey:X2}";

    /// <summary>True for keys that can be the main key of a shortcut.</summary>
    public static bool IsSupportedKey(int virtualKey) => VkToName.ContainsKey(virtualKey);

    private static Dictionary<string, int> BuildNameTable()
    {
        var t = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (char c = 'A'; c <= 'Z'; c++) t[c.ToString()] = c;
        for (char c = '0'; c <= '9'; c++) t[c.ToString()] = c;
        for (int i = 1; i <= 24; i++) t["F" + i] = 0x70 + i - 1;
        for (int i = 0; i <= 9; i++) t["NUM" + i] = 0x60 + i;

        // First name listed for a code is the one ToString() prints.
        (string, int)[] named =
        {
            ("SPACE", 0x20), ("ENTER", 0x0D), ("RETURN", 0x0D), ("TAB", 0x09), ("ESC", 0x1B), ("ESCAPE", 0x1B),
            ("BACKSPACE", 0x08), ("INSERT", 0x2D), ("INS", 0x2D), ("DELETE", 0x2E), ("DEL", 0x2E),
            ("HOME", 0x24), ("END", 0x23), ("PAGEUP", 0x21), ("PGUP", 0x21), ("PAGEDOWN", 0x22), ("PGDN", 0x22),
            ("LEFT", 0x25), ("UP", 0x26), ("RIGHT", 0x27), ("DOWN", 0x28),
            ("PAUSE", 0x13), ("PRINTSCREEN", 0x2C), ("PRTSC", 0x2C),
            (";", 0xBA), ("=", 0xBB), (",", 0xBC), ("-", 0xBD), (".", 0xBE), ("/", 0xBF), ("`", 0xC0),
            ("[", 0xDB), ("\\", 0xDC), ("]", 0xDD), ("'", 0xDE),
        };
        foreach (var (name, code) in named)
            t.TryAdd(name, code);
        return t;
    }
}
