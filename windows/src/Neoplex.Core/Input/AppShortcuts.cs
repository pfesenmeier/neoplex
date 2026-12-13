using System.Collections.Frozen;

namespace Neoplex.Core.Input;

/// <summary>What an app shortcut does.</summary>
public enum AppCommand
{
    NewWindow,
    CloseWindow,
    /// <summary>Opens the + popover to connect to a server or start one in a new tab.</summary>
    NewTab,
    /// <summary>Detaches the selected tab from its server, or asks Detach or Quit for one the window started.</summary>
    CloseTab,
    Switcher,
    TextBigger,
    TextSmaller,
    TextReset,
    Settings,
    /// <summary>A Windows-key chord. Windows itself handles these; the app does nothing.</summary>
    System,
}

/// <summary>
/// The chords the app keeps for itself (docs/windows.md, WQ5). With no Cmd
/// key, every Ctrl and Alt chord belongs to nvim, apart from a short set of
/// Ctrl+Shift chords, Alt+F4 and anything with the Windows key.
/// </summary>
/// <param name="ctrlShift">Ctrl+Shift+key, by virtual-key code. Settings can replace this table.</param>
public sealed class AppShortcuts(IReadOnlyDictionary<int, AppCommand> ctrlShift)
{
    private const int VK_F4 = 0x73;

    public static readonly AppShortcuts Default = new(new Dictionary<int, AppCommand>
    {
        ['N'] = AppCommand.NewWindow,
        ['T'] = AppCommand.NewTab,
        ['W'] = AppCommand.CloseTab,
        ['O'] = AppCommand.Switcher,
        [0xBB] = AppCommand.TextBigger,  // VK_OEM_PLUS, the =/+ key
        [0x6B] = AppCommand.TextBigger,  // VK_ADD, numpad +
        [0xBD] = AppCommand.TextSmaller, // VK_OEM_MINUS
        [0x6D] = AppCommand.TextSmaller, // VK_SUBTRACT, numpad -
        ['0'] = AppCommand.TextReset,
        [0xBC] = AppCommand.Settings,    // VK_OEM_COMMA
    });

    private readonly FrozenDictionary<int, AppCommand> _ctrlShift = ctrlShift.ToFrozenDictionary();

    public AppCommand? Find(KeyPress press)
    {
        var mods = press.Modifiers;
        if (mods.HasFlag(KeyModifiers.Windows)) return AppCommand.System;
        if (mods == KeyModifiers.Alt && press.VirtualKey == VK_F4) return AppCommand.CloseWindow;
        if (mods == (KeyModifiers.Control | KeyModifiers.Shift) && _ctrlShift.TryGetValue(press.VirtualKey, out var command))
            return command;
        return null;
    }
}
