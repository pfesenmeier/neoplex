using System.Collections.Frozen;

namespace Neoplex.Core.Input;

[Flags]
public enum KeyModifiers : byte
{
    None = 0,
    Shift = 1 << 0,
    Control = 1 << 1,
    Alt = 1 << 2,
    /// <summary>The Windows key. Kept for the app; never sent to nvim.</summary>
    Windows = 1 << 3,
}

/// <summary>
/// A key press, described without WinUI so the translation can be tested
/// anywhere. The app fills it in from a KeyDown event and the keyboard layout.
/// </summary>
/// <param name="VirtualKey">The Win32 virtual-key code (VK_*).</param>
/// <param name="Modifiers">Modifiers held. AltGr must already be taken out (see <paramref name="IsAltGr"/>).</param>
/// <param name="Characters">What the key types on the current layout with no modifiers, or null.</param>
/// <param name="ShiftedCharacters">What it types with only Shift, or null.</param>
/// <param name="IsAltGr">
/// Right Alt on a layout with AltGr. Windows reports it as Ctrl+Alt; it types
/// a character (e.g. @ on German layouts), so it is text, not a chord.
/// </param>
public readonly record struct KeyPress(
    int VirtualKey,
    KeyModifiers Modifiers,
    string? Characters = null,
    string? ShiftedCharacters = null,
    bool IsAltGr = false);

public abstract record KeyAction
{
    /// <summary>Send these keys to nvim with nvim_input.</summary>
    public sealed record Input(string Keys) : KeyAction;
    /// <summary>Leave it to the text input path (CharacterReceived): plain typing, dead keys, IME.</summary>
    public sealed record Text : KeyAction { public static readonly Text Instance = new(); }
    /// <summary>A chord the app keeps (Alt+F4 for now; docs/windows.md WQ5). nvim never sees it.</summary>
    public sealed record AppShortcut : KeyAction { public static readonly AppShortcut Instance = new(); }
}

/// <summary>
/// Turns Windows key presses into nvim_input notation. The Windows
/// counterpart of the Mac app's KeyTranslator, following the policy in
/// docs/windows.md (WQ5): every Ctrl and Alt chord goes to nvim, and Alt is Meta.
/// </summary>
public static class KeyTranslator
{
    public static KeyAction Translate(KeyPress press)
    {
        var mods = press.Modifiers;
        if (press.IsAltGr) return KeyAction.Text.Instance;
        if (mods.HasFlag(KeyModifiers.Alt) && press.VirtualKey == 0x73) return KeyAction.AppShortcut.Instance; // Alt+F4
        if (mods.HasFlag(KeyModifiers.Windows)) return KeyAction.AppShortcut.Instance;

        if (SpecialKeys.TryGetValue(press.VirtualKey, out var name))
            return new KeyAction.Input($"<{Prefix(mods, includeShift: true)}{name}>");

        bool chord = mods.HasFlag(KeyModifiers.Control) || mods.HasFlag(KeyModifiers.Alt);
        if (!chord) return KeyAction.Text.Instance;

        if (BaseCharacters(press) is not var (plain, shifted)) return KeyAction.Text.Instance;

        string prefix = Prefix(mods, includeShift: false);
        string key;
        if (mods.HasFlag(KeyModifiers.Shift) && plain.Length == 1 && char.IsLetter(plain[0]))
        {
            // nvim folds <M-S-j> into <M-J> but keeps <C-S-a> apart from <C-a>.
            prefix += "S-";
            key = plain.ToLowerInvariant();
        }
        else
        {
            // Shift already picked the character (Shift-2 is "@"), so it isn't repeated.
            key = mods.HasFlag(KeyModifiers.Shift) ? shifted : plain;
        }
        return new KeyAction.Input($"<{prefix}{KeyName(key)}>");
    }

    private static string Prefix(KeyModifiers mods, bool includeShift)
    {
        var p = "";
        if (mods.HasFlag(KeyModifiers.Control)) p += "C-";
        if (mods.HasFlag(KeyModifiers.Alt)) p += "M-";
        if (includeShift && mods.HasFlag(KeyModifiers.Shift)) p += "S-";
        return p;
    }

    /// <summary>Escapes typed text for nvim_input, where only "&lt;" is special.</summary>
    public static string Escape(string text) => text.Replace("<", "<lt>");

    /// <summary>The name of a character inside &lt;…&gt;.</summary>
    internal static string KeyName(string key) => key switch
    {
        " " => "Space",
        "<" => "lt",
        "\\" => "Bslash",
        "|" => "Bar",
        _ => key,
    };

    /// <summary>
    /// The unshifted and shifted character of the key, from the current layout
    /// when it types printable ASCII, otherwise from the key's own letter or
    /// digit (VK_A…VK_Z and VK_0…VK_9 are their ASCII codes on every layout),
    /// so &lt;C-…&gt; chords still work on Russian or Greek layouts.
    /// </summary>
    private static (string Plain, string Shifted)? BaseCharacters(KeyPress press)
    {
        if (IsPrintableAscii(press.Characters))
        {
            var shifted = IsPrintableAscii(press.ShiftedCharacters) ? press.ShiftedCharacters! : press.Characters!;
            return (press.Characters!, shifted);
        }
        int vk = press.VirtualKey;
        if (vk is >= 'A' and <= 'Z') return (((char)(vk + 32)).ToString(), ((char)vk).ToString());
        if (vk is >= '0' and <= '9') return (((char)vk).ToString(), ((char)vk).ToString());
        // A non-ASCII letter with no ASCII equivalent can still be sent as itself.
        if (press.Characters is { Length: 1 } c && c[0] >= 0xA0)
            return (c, press.ShiftedCharacters is { Length: 1 } s ? s : c);
        return null;
    }

    private static bool IsPrintableAscii(string? s) => s is { Length: 1 } && s[0] is >= ' ' and <= '~';

    /// <summary>Keys that have a name in nvim, by VK code. Numpad digits type their character.</summary>
    internal static readonly FrozenDictionary<int, string> SpecialKeys = BuildSpecialKeys().ToFrozenDictionary();

    private static Dictionary<int, string> BuildSpecialKeys()
    {
        var keys = new Dictionary<int, string>
        {
            [0x08] = "BS",
            [0x09] = "Tab",
            [0x0D] = "CR",
            [0x1B] = "Esc",
            [0x21] = "PageUp",
            [0x22] = "PageDown",
            [0x23] = "End",
            [0x24] = "Home",
            [0x25] = "Left",
            [0x26] = "Up",
            [0x27] = "Right",
            [0x28] = "Down",
            [0x2D] = "Insert",
            [0x2E] = "Del",
        };
        for (int i = 0; i < 24; i++) keys[0x70 + i] = $"F{i + 1}";
        return keys;
    }
}
