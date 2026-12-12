using Neoplex.Core.Redraw;

namespace Neoplex.Core.Model;

/// <summary>Blink timings in milliseconds.</summary>
public readonly record struct CursorBlink(int Wait, int On, int Off);

/// <summary>
/// How the cursor looks in the current mode, from <c>mode_info_set</c> and
/// <c>mode_change</c>, with nvim's defaults filled in.
/// </summary>
/// <param name="CellPercentage">How much of the cell a vertical or horizontal cursor covers, 1–100.</param>
/// <param name="AttrId">The highlight the cursor is drawn with. 0 means reverse the cell.</param>
/// <param name="Blink">Null when the cursor doesn't blink.</param>
public readonly record struct CursorStyle(CursorShape Shape, int CellPercentage, int AttrId, CursorBlink? Blink)
{
    /// <summary>The style nvim uses when guicursor is empty or cursor styling is off.</summary>
    public static readonly CursorStyle Block = new(CursorShape.Block, 100, 0, null);

    public static CursorStyle From(ModeInfo info)
    {
        var shape = info.CursorShape ?? CursorShape.Block;
        // nvim leaves cell_percentage out or at 0 when guicursor gives no
        // size; its TUI then uses 25% for a bar or underline.
        int percentage = info.CellPercentage ?? 0;
        int cell = percentage > 0 ? Math.Min(percentage, 100) : (shape == CursorShape.Block ? 100 : 25);
        // A zero in any of the three turns blinking off (:h guicursor).
        CursorBlink? blink = info is { BlinkWait: > 0, BlinkOn: > 0, BlinkOff: > 0 }
            ? new CursorBlink(info.BlinkWait.Value, info.BlinkOn.Value, info.BlinkOff.Value)
            : null;
        return new CursorStyle(shape, cell, info.AttrId ?? 0, blink);
    }
}
