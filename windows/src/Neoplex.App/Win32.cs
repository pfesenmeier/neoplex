using System.Runtime.InteropServices;
using System.Text;
using Neoplex.Core.Input;

namespace Neoplex.App;

/// <summary>The few Win32 calls WinUI doesn't wrap: key state and the keyboard layout.</summary>
internal static partial class Win32
{
    private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_CAPITAL = 0x14;
    private const int VK_LWIN = 0x5B, VK_RWIN = 0x5C, VK_LCONTROL = 0xA2, VK_RMENU = 0xA5;

    [LibraryImport("user32.dll")]
    private static partial short GetKeyState(int virtualKey);

    [LibraryImport("user32.dll")]
    internal static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial nint GetKeyboardLayout(uint threadId);

    [LibraryImport("user32.dll", EntryPoint = "ToUnicodeEx")]
    private static unsafe partial int ToUnicodeEx(uint virtualKey, uint scanCode, byte* keyState, char* buffer, int bufferSize, uint flags, nint layout);

    private static bool IsDown(int vk) => GetKeyState(vk) < 0;

    internal static bool IsModifierKey(int vk) =>
        vk is VK_SHIFT or VK_CONTROL or VK_MENU or VK_CAPITAL or VK_LWIN or VK_RWIN or (>= 0xA0 and <= 0xA5);

    /// <summary>
    /// Builds a <see cref="KeyPress"/> for the key going down now: modifiers
    /// from the key state, and what the key types on the current layout
    /// unshifted and shifted, asked without disturbing dead-key state.
    /// </summary>
    internal static KeyPress DescribeKey(int vk, uint scanCode)
    {
        bool ctrl = IsDown(VK_CONTROL), alt = IsDown(VK_MENU);
        var mods = KeyModifiers.None;
        if (IsDown(VK_SHIFT)) mods |= KeyModifiers.Shift;
        if (ctrl) mods |= KeyModifiers.Control;
        if (alt) mods |= KeyModifiers.Alt;
        if (IsDown(VK_LWIN) || IsDown(VK_RWIN)) mods |= KeyModifiers.Windows;

        // Only chords need the layout lookup; plain typing goes through WM_CHAR.
        if (!ctrl && !alt) return new KeyPress(vk, mods);

        var layout = GetKeyboardLayout(0);
        // AltGr arrives as LeftCtrl + RightAlt. It is AltGr only if that
        // combination types something on this layout (docs/windows.md, Keyboard).
        if (IsDown(VK_RMENU) && IsDown(VK_LCONTROL))
        {
            var altGrText = Translate(vk, scanCode, layout, shift: mods.HasFlag(KeyModifiers.Shift), altGr: true);
            if (altGrText is { Length: > 0 } && altGrText[0] >= ' ')
                return new KeyPress(vk, mods & ~(KeyModifiers.Control | KeyModifiers.Alt), IsAltGr: true);
        }
        return new KeyPress(vk, mods,
            Translate(vk, scanCode, layout, shift: false, altGr: false),
            Translate(vk, scanCode, layout, shift: true, altGr: false));
    }

    private static unsafe string? Translate(int vk, uint scanCode, nint layout, bool shift, bool altGr)
    {
        // stackalloc zero-fills, so every other key reads as up.
        Span<byte> state = stackalloc byte[256];
        if (shift) state[VK_SHIFT] = 0x80;
        if (altGr)
        {
            state[VK_CONTROL] = 0x80;
            state[VK_MENU] = 0x80;
        }
        char* buffer = stackalloc char[8];
        int n;
        fixed (byte* statePtr = state)
        {
            // Flag 0x4: don't change the keyboard state, so a pending dead key survives the lookup.
            n = ToUnicodeEx((uint)vk, scanCode, statePtr, buffer, 8, 0x4, layout);
        }
        if (n <= 0) return null;
        return new string(buffer, 0, n);
    }
}
