using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TrayTra.Core.Hotkeys;

namespace TrayTra.Settings;

/// <summary>
/// Shortcut recorder. Click the box (a caret blinks), then press the keys together or one after
/// another: Ctrl shows "Ctrl + ", Alt adds "Alt + ", a letter completes "Ctrl + Alt + M".
/// Backspace removes the last key, Delete clears the shortcut (turned off), Esc undoes the edit.
/// An unfinished shortcut ("Ctrl + Alt + ") goes back to the saved one when you leave the box.
/// The rules live in <see cref="ShortcutDraft"/>. While the box has focus, TrayTra's global
/// shortcuts are suspended (see <see cref="RecordingChanged"/>) so pressing them here doesn't
/// start a recording.
/// </summary>
internal sealed class ShortcutBox : TextBox
{
    /// <summary>The saved form, e.g. "Ctrl+Alt+M"; empty = turned off. Bind this, not Text.</summary>
    public static readonly DependencyProperty GestureProperty = DependencyProperty.Register(
        nameof(Gesture), typeof(string), typeof(ShortcutBox),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            (d, _) => ((ShortcutBox)d).OnGesturePropertyChanged()));

    private ShortcutDraft _draft = new();
    private bool _updating;

    public ShortcutBox()
    {
        IsReadOnly = true;
        IsReadOnlyCaretVisible = true; // the blinking caret shows where the next key goes
        IsUndoEnabled = false;
        AllowDrop = false;
        ContextMenu = null;
        Cursor = Cursors.IBeam;
        InputMethod.SetIsInputMethodEnabled(this, false);
        ToolTip = "Click, then press the keys (together or one by one). Backspace removes the last key, Delete clears.";
    }

    public string Gesture
    {
        get => (string)GetValue(GestureProperty);
        set => SetValue(GestureProperty, value);
    }

    /// <summary>true when the box starts listening for keys, false when it stops.</summary>
    public event Action<bool>? RecordingChanged;

    /// <summary>The saved shortcut changed (complete, or cleared).</summary>
    public event Action? GestureChanged;

    /// <summary>A short hint for the user ("Add Ctrl, Alt, Shift or Win before M."), or null to clear it.</summary>
    public event Action<string?>? Hint;

    private void OnGesturePropertyChanged()
    {
        if (!_updating)
        {
            _draft = ShortcutDraft.From(Gesture);
            Render();
        }
        GestureChanged?.Invoke();
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        RecordingChanged?.Invoke(true);
        Render();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        RecordingChanged?.Invoke(false);
        if (!_draft.IsComplete && !_draft.IsEmpty)
        {
            // Unfinished ("Ctrl + Alt + "): keep the saved shortcut.
            _draft = ShortcutDraft.From(Gesture);
            Render();
        }
        Hint?.Invoke(null);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        Key key = e.Key switch
        {
            Key.System => e.SystemKey,          // keys pressed with Alt
            Key.ImeProcessed => e.ImeProcessedKey,
            _ => e.Key,
        };
        var held = HeldModifiers();

        // Tab moves focus; Esc undoes an unfinished edit, or else closes the window as usual.
        if (key == Key.Tab && held == KeyModifiers.None)
            return;
        if (key == Key.Escape && held == KeyModifiers.None)
        {
            if (_draft.ToGesture() != Gesture)
            {
                _draft = ShortcutDraft.From(Gesture);
                Render();
                Hint?.Invoke(null);
                e.Handled = true;
            }
            return;
        }

        e.Handled = true;
        if (e.IsRepeat)
            return;

        string? hint = null;
        if (key == Key.Back && held == KeyModifiers.None)
            _draft.Backspace();
        else if (key == Key.Delete && held == KeyModifiers.None)
            _draft.Clear();
        else if (ModifierOf(key) is { } modifier)
            _draft.PressModifier(modifier);
        else
            hint = _draft.PressKey(KeyInterop.VirtualKeyFromKey(key), held);

        Commit();
        Hint?.Invoke(hint ?? (_draft.IsComplete || _draft.IsEmpty ? null : "Now press the main key, e.g. a letter or F1–F12."));
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        // Releasing Alt would otherwise move focus to the window's menu mode.
        e.Handled = true;
    }

    // A mouse click shouldn't select text or move the caret: it always sits at the end.
    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        Focus();
        Render();
    }

    /// <summary>Saves a complete or cleared shortcut; an unfinished one is only shown.</summary>
    private void Commit()
    {
        if (_draft.ToGesture() is { } gesture && gesture != Gesture)
        {
            _updating = true;
            try { Gesture = gesture; }
            finally { _updating = false; }
        }
        Render();
    }

    private void Render()
    {
        Text = _draft.Display;
        CaretIndex = Text.Length;
        if (IsKeyboardFocused)
            ScrollToEnd();
    }

    private static KeyModifiers? ModifierOf(Key key) => key switch
    {
        Key.LeftCtrl or Key.RightCtrl => KeyModifiers.Ctrl,
        Key.LeftAlt or Key.RightAlt => KeyModifiers.Alt,
        Key.LeftShift or Key.RightShift => KeyModifiers.Shift,
        Key.LWin or Key.RWin => KeyModifiers.Win,
        _ => null,
    };

    private static KeyModifiers HeldModifiers()
    {
        var m = KeyModifiers.None;
        var wpf = Keyboard.Modifiers;
        if (wpf.HasFlag(ModifierKeys.Control)) m |= KeyModifiers.Ctrl;
        if (wpf.HasFlag(ModifierKeys.Alt)) m |= KeyModifiers.Alt;
        if (wpf.HasFlag(ModifierKeys.Shift)) m |= KeyModifiers.Shift;
        if (wpf.HasFlag(ModifierKeys.Windows)) m |= KeyModifiers.Win;
        return m;
    }
}
