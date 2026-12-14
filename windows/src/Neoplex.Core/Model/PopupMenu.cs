namespace Neoplex.Core.Model;

/// <summary>One completion item from <c>popupmenu_show</c>, as in <c>:h complete-items</c>.</summary>
public sealed record PopupMenuItem(string Word, string Kind = "", string Menu = "", string Info = "");

/// <summary>
/// nvim's popup menu, sent with <c>ext_popupmenu</c>: built-in completion
/// and the wildmenu with <c>wildoptions=pum</c>. The app draws it instead of
/// nvim drawing it into the grid.
/// </summary>
/// <param name="Selected">The selected item, or -1 for none.</param>
/// <param name="Row">The anchor row: the first character of the completed word is there.</param>
/// <param name="Col">The anchor column.</param>
/// <param name="Grid">The grid the anchor is on; -1 means the external cmdline.</param>
public sealed record PopupMenu(IReadOnlyList<PopupMenuItem> Items, int Selected, int Row, int Col, int Grid)
{
    /// <summary>The selected item, or null.</summary>
    public PopupMenuItem? SelectedItem => Selected >= 0 && Selected < Items.Count ? Items[Selected] : null;

    /// <summary>
    /// Where a menu of <paramref name="width"/> by <paramref name="height"/>
    /// goes in an area of <paramref name="areaWidth"/> by <paramref name="areaHeight"/>,
    /// for an anchor cell at (<paramref name="anchorX"/>, <paramref name="anchorTop"/>)
    /// to (…, <paramref name="anchorBottom"/>). It goes below the anchor when it
    /// fits there or there is more room below than above, otherwise above, and
    /// is cut to the room it has. It starts at the anchor's left edge, moved left
    /// to stay in the area. Any unit works, as long as all are the same.
    /// </summary>
    public static (double Left, double Top, double Height) Place(
        double anchorX, double anchorTop, double anchorBottom, double width, double height, double areaWidth, double areaHeight)
    {
        double left = Math.Max(0, Math.Min(anchorX, areaWidth - width));
        double below = Math.Max(0, areaHeight - anchorBottom);
        double above = Math.Max(0, anchorTop);
        if (below >= height || below >= above) return (left, anchorBottom, Math.Min(height, below));
        double h = Math.Min(height, above);
        return (left, anchorTop - h, h);
    }
}
