using TrayTra.Core.Hotkeys;

namespace TrayTra.Tests;

public sealed class ShortcutDraftTests
{
    private const int VkM = 'M', VkD = 'D', VkF12 = 0x7B, VkF13 = 0x7C;

    [Fact]
    public void Starts_from_the_saved_shortcut()
    {
        var d = ShortcutDraft.From("Ctrl+Alt+D");
        Assert.True(d.IsComplete);
        Assert.Equal("Ctrl + Alt + D", d.Display);
        Assert.Equal("Ctrl+Alt+D", d.ToGesture());
    }

    [Fact]
    public void Keys_pressed_one_after_another_build_the_shortcut()
    {
        var d = ShortcutDraft.From("");
        d.PressModifier(KeyModifiers.Ctrl);
        Assert.Equal("Ctrl + ", d.Display);
        Assert.Null(d.ToGesture()); // incomplete: nothing to save yet
        d.PressModifier(KeyModifiers.Alt);
        Assert.Equal("Ctrl + Alt + ", d.Display);
        Assert.Null(d.PressKey(VkM, KeyModifiers.None));
        Assert.Equal("Ctrl + Alt + M", d.Display);
        Assert.Equal("Ctrl+Alt+M", d.ToGesture());
    }

    [Fact]
    public void A_chord_replaces_the_old_shortcut()
    {
        var d = ShortcutDraft.From("Ctrl+Alt+D");
        d.PressModifier(KeyModifiers.Ctrl);              // first key of the new chord starts over
        Assert.Equal("Ctrl + ", d.Display);
        d.PressModifier(KeyModifiers.Shift);
        Assert.Null(d.PressKey(VkM, KeyModifiers.Ctrl | KeyModifiers.Shift));
        Assert.Equal("Ctrl+Shift+M", d.ToGesture());
    }

    [Fact]
    public void Modifiers_are_shown_in_a_fixed_order()
    {
        var d = ShortcutDraft.From("");
        d.PressModifier(KeyModifiers.Shift);
        d.PressModifier(KeyModifiers.Ctrl);
        Assert.Equal("Ctrl + Shift + ", d.Display);
    }

    [Fact]
    public void Backspace_removes_one_part_at_a_time()
    {
        var d = ShortcutDraft.From("Ctrl+Alt+D");
        d.Backspace();
        Assert.Equal("Ctrl + Alt + ", d.Display);
        Assert.Null(d.ToGesture());
        d.Backspace();
        Assert.Equal("Ctrl + ", d.Display);
        d.Backspace();
        Assert.Equal("", d.Display);
        Assert.Equal("", d.ToGesture()); // cleared = shortcut turned off
        d.Backspace();                   // nothing left: no-op
        Assert.True(d.IsEmpty);
    }

    [Fact]
    public void After_backspace_a_new_key_completes_the_remaining_modifiers()
    {
        var d = ShortcutDraft.From("Ctrl+Alt+D");
        d.Backspace();
        Assert.Null(d.PressKey(VkM, KeyModifiers.None));
        Assert.Equal("Ctrl+Alt+M", d.ToGesture());
    }

    [Fact]
    public void Clear_empties_everything()
    {
        var d = ShortcutDraft.From("Ctrl+Alt+D");
        d.Clear();
        Assert.True(d.IsEmpty);
        Assert.Equal("", d.ToGesture());
    }

    [Fact]
    public void A_plain_letter_is_rejected_with_a_hint_and_nothing_changes()
    {
        var d = ShortcutDraft.From("");
        string? error = d.PressKey(VkM, KeyModifiers.None);
        Assert.Equal("Add Ctrl, Alt, Shift or Win before M.", error);
        Assert.True(d.IsEmpty);
    }

    [Fact]
    public void F13_to_F24_work_without_modifiers()
    {
        var d = ShortcutDraft.From("");
        Assert.Null(d.PressKey(VkF13, KeyModifiers.None));
        Assert.Equal("F13", d.ToGesture());
    }

    [Fact]
    public void Unsupported_keys_are_rejected()
    {
        var d = ShortcutDraft.From("Ctrl+Alt+D");
        Assert.NotNull(d.PressKey(0xAD /* volume mute */, KeyModifiers.Ctrl));
        Assert.Equal("Ctrl+Alt+D", d.ToGesture());
    }

    [Fact]
    public void A_new_key_after_a_complete_shortcut_uses_only_the_held_modifiers()
    {
        var d = ShortcutDraft.From("Ctrl+Alt+D");
        Assert.Null(d.PressKey(VkF12, KeyModifiers.Ctrl));
        Assert.Equal("Ctrl+F12", d.ToGesture());
    }

    [Fact]
    public void Invalid_saved_text_starts_empty()
    {
        Assert.True(ShortcutDraft.From("Ctrl+Nope").IsEmpty);
        Assert.True(ShortcutDraft.From(null).IsEmpty);
    }
}
