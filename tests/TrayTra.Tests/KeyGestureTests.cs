using TrayTra.Core.Hotkeys;

namespace TrayTra.Tests;

public class KeyGestureTests
{
    [Theory]
    [InlineData("Ctrl+Alt+M", KeyModifiers.Ctrl | KeyModifiers.Alt, 'M')]
    [InlineData("alt+ctrl+m", KeyModifiers.Ctrl | KeyModifiers.Alt, 'M')]
    [InlineData(" Ctrl + Shift + 5 ", KeyModifiers.Ctrl | KeyModifiers.Shift, '5')]
    [InlineData("Win+Alt+D", KeyModifiers.Win | KeyModifiers.Alt, 'D')]
    [InlineData("Ctrl+Alt+F12", KeyModifiers.Ctrl | KeyModifiers.Alt, 0x7B)]
    [InlineData("Control+Space", KeyModifiers.Ctrl, 0x20)]
    [InlineData("F13", KeyModifiers.None, 0x7C)]
    public void Parses_valid_gestures(string text, KeyModifiers mods, int vk)
    {
        Assert.True(KeyGesture.TryParse(text, out var g));
        Assert.Equal(new KeyGesture(mods, vk), g);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("M")]                 // no modifier
    [InlineData("Ctrl+Alt")]          // no key
    [InlineData("Ctrl+M+N")]          // two keys
    [InlineData("Ctrl+Banana")]       // unknown key
    [InlineData("Ctrl+")]             // dangling plus
    public void Rejects_invalid_gestures(string? text)
    {
        Assert.False(KeyGesture.TryParse(text, out _));
    }

    [Theory]
    [InlineData("alt+ctrl+m", "Ctrl+Alt+M")]
    [InlineData("ctrl+alt+f12", "Ctrl+Alt+F12")]
    [InlineData("shift+win+ctrl+alt+pgup", "Ctrl+Alt+Shift+Win+PAGEUP")]
    [InlineData("ctrl+alt+esc", "Ctrl+Alt+ESC")]
    public void ToString_is_canonical_and_round_trips(string input, string expected)
    {
        Assert.True(KeyGesture.TryParse(input, out var g));
        Assert.Equal(expected, g.ToString());
        Assert.True(KeyGesture.TryParse(g.ToString(), out var again));
        Assert.Equal(g, again);
    }
}
