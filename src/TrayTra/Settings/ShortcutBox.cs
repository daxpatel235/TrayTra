using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TrayTra.Core.Hotkeys;
using KeyGesture = TrayTra.Core.Hotkeys.KeyGesture;

namespace TrayTra.Settings;

/// <summary>
/// Key recorder: click the box, press the shortcut, and it shows e.g. "Ctrl+Alt+M".
/// Backspace or Delete clears it (shortcut disabled). While the box has focus, TrayTra's global
/// shortcuts are suspended (see <see cref="RecordingChanged"/>) so pressing them here doesn't
/// start a recording.
/// </summary>
internal sealed class ShortcutBox : TextBox
{
    public ShortcutBox()
    {
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        IsUndoEnabled = false;
        Cursor = Cursors.Hand;
        ToolTip = "Click, then press the new shortcut. Backspace clears it.";
        MinWidth = 180;
    }

    /// <summary>true when the box starts listening for keys, false when it stops.</summary>
    public event Action<bool>? RecordingChanged;

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        RecordingChanged?.Invoke(true);
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        RecordingChanged?.Invoke(false);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        // Leave Tab (move focus) and Esc (close the window) alone.
        if (key is Key.Tab or Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
            return;
        e.Handled = true;

        if (key is Key.Back or Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
        {
            Text = "";
            return;
        }

        // A modifier on its own isn't a shortcut yet — wait for the main key.
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift
            or Key.RightShift or Key.LWin or Key.RWin or Key.None)
            return;

        var mods = KeyModifiers.None;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) mods |= KeyModifiers.Ctrl;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) mods |= KeyModifiers.Alt;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) mods |= KeyModifiers.Shift;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) mods |= KeyModifiers.Win;

        // Round-trip through the parser so only shortcuts the app can actually use are accepted
        // (it rejects e.g. a plain letter with no modifier).
        string text = new KeyGesture(mods, KeyInterop.VirtualKeyFromKey(key)).ToString();
        if (KeyGesture.TryParse(text, out _))
            Text = text;
    }
}
