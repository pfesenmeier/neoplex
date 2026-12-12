using Neoplex.Core.Input;
using static Neoplex.Core.Input.KeyModifiers;

namespace Neoplex.Core.Tests;

public class KeyTranslatorTests
{
    private static string? Keys(int vk, KeyModifiers mods, string? chars = null, string? shifted = null, bool altGr = false) =>
        KeyTranslator.Translate(new KeyPress(vk, mods, chars, shifted, altGr)) switch
        {
            KeyAction.Input i => i.Keys,
            KeyAction.Text => "text",
            KeyAction.AppShortcut => "app",
            _ => null,
        };

    [Theory]
    [InlineData(0x0D, None, "<CR>")]
    [InlineData(0x1B, None, "<Esc>")]
    [InlineData(0x08, None, "<BS>")]
    [InlineData(0x09, Shift, "<S-Tab>")]
    [InlineData(0x25, Control, "<C-Left>")]
    [InlineData(0x26, Control | Alt | Shift, "<C-M-S-Up>")]
    [InlineData(0x70, None, "<F1>")]
    [InlineData(0x87, None, "<F24>")]
    [InlineData(0x2E, None, "<Del>")]
    public void SpecialKeys(int vk, KeyModifiers mods, string expected) => Assert.Equal(expected, Keys(vk, mods));

    [Fact]
    public void PlainTypingIsText()
    {
        Assert.Equal("text", Keys('A', None, "a", "A"));
        Assert.Equal("text", Keys('A', Shift, "a", "A"));
        Assert.Equal("text", Keys(0x20, None, " ", " "));
    }

    [Fact]
    public void ControlAndAltChords()
    {
        Assert.Equal("<C-a>", Keys('A', Control, "a", "A"));
        Assert.Equal("<C-S-a>", Keys('A', Control | Shift, "a", "A"));
        Assert.Equal("<M-x>", Keys('X', Alt, "x", "X"));
        Assert.Equal("<M-S-x>", Keys('X', Alt | Shift, "x", "X"));
        Assert.Equal("<C-Space>", Keys(0x20, Control, " ", " "));
        Assert.Equal("<C-@>", Keys('2', Control | Shift, "2", "@"));
        Assert.Equal("<C-Bslash>", Keys(0xDC, Control, "\\", "|"));
        Assert.Equal("<M-lt>", Keys(0xBC, Alt | Shift, ",", "<"));
    }

    [Fact]
    public void NonLatinLayoutsFallBackToTheKeysLetter() =>
        // Ctrl+С on a Russian layout is the C key.
        Assert.Equal("<C-c>", Keys('C', Control, "с", "С"));

    [Fact]
    public void AltGrTypes() => Assert.Equal("text", Keys('Q', Control | Alt, "q", "Q", altGr: true));

    [Fact]
    public void AppKeepsAltF4AndWindowsKey()
    {
        Assert.Equal("app", Keys(0x73, Alt));
        Assert.Equal("app", Keys('E', Windows, "e", "E"));
    }

    [Fact]
    public void EscapesLessThan() => Assert.Equal("a<lt>b", KeyTranslator.Escape("a<b"));
}
