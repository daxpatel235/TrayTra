namespace TrayTra.Core.Hotkeys;

/// <summary>
/// What the user is typing into a shortcut box. Keys can be pressed together (Ctrl+Alt+M as one
/// chord) or one after another (Ctrl, then Alt, then M): modifiers collect until a main key
/// completes the shortcut. Backspace removes the last part, Delete clears everything.
/// The Settings window's ShortcutBox only displays this; all rules live here so they are tested.
/// </summary>
public sealed class ShortcutDraft
{
    public KeyModifiers Modifiers { get; private set; }

    /// <summary>The main key (virtual-key code) once the shortcut is complete.</summary>
    public int? Key { get; private set; }

    /// <summary>A modifier set plus a usable main key.</summary>
    public bool IsComplete => Key is not null;

    public bool IsEmpty => Key is null && Modifiers == KeyModifiers.None;

    /// <summary>Starts from a saved shortcut ("Ctrl+Alt+M"); empty or invalid text gives an empty draft.</summary>
    public static ShortcutDraft From(string? gesture)
    {
        var d = new ShortcutDraft();
        if (KeyGesture.TryParse(gesture, out var g))
        {
            d.Modifiers = g.Value.Modifiers;
            d.Key = g.Value.VirtualKey;
        }
        return d;
    }

    /// <summary>A modifier went down. After a complete shortcut, it starts a new one.</summary>
    public void PressModifier(KeyModifiers modifier)
    {
        if (IsComplete)
            Clear();
        Modifiers |= modifier;
    }

    /// <summary>
    /// A main key went down while <paramref name="held"/> modifiers are pressed. Completes the shortcut,
    /// or returns a message saying why the key can't be used (the draft is then unchanged).
    /// </summary>
    public string? PressKey(int virtualKey, KeyModifiers held)
    {
        if (!KeyGesture.IsSupportedKey(virtualKey))
            return "That key can't be used in a shortcut.";

        var modifiers = (IsComplete ? KeyModifiers.None : Modifiers) | held;
        if (!KeyGesture.TryParse(new KeyGesture(modifiers, virtualKey).ToString(), out _))
            return $"Add Ctrl, Alt, Shift or Win before {KeyGesture.KeyName(virtualKey)}.";

        Modifiers = modifiers;
        Key = virtualKey;
        return null;
    }

    /// <summary>Removes the last part: the main key first, then the modifiers from right to left.</summary>
    public void Backspace()
    {
        if (Key is not null)
        {
            Key = null;
            return;
        }
        foreach (var m in new[] { KeyModifiers.Win, KeyModifiers.Shift, KeyModifiers.Alt, KeyModifiers.Ctrl })
        {
            if (Modifiers.HasFlag(m))
            {
                Modifiers &= ~m;
                return;
            }
        }
    }

    public void Clear()
    {
        Modifiers = KeyModifiers.None;
        Key = null;
    }

    /// <summary>The saved form, e.g. "Ctrl+Alt+M"; empty when cleared; null while incomplete.</summary>
    public string? ToGesture() =>
        IsComplete ? new KeyGesture(Modifiers, Key!.Value).ToString()
        : IsEmpty ? ""
        : null;

    /// <summary>
    /// What the box shows: "Ctrl + Alt + M" when complete; "Ctrl + Alt + " while waiting for the
    /// main key (the caret blinks after the last "+").
    /// </summary>
    public string Display
    {
        get
        {
            var parts = KeyGesture.ModifierNames(Modifiers).ToList();
            if (Key is { } key)
                return string.Join(" + ", [.. parts, KeyGesture.KeyName(key)]);
            return parts.Count == 0 ? "" : string.Join(" + ", parts) + " + ";
        }
    }
}
