using Neoplex.Core.MsgPack;

namespace Neoplex.Core.Model;

/// <summary>One tabpage from <c>tabline_update</c>: its handle and the name of the buffer in its current window.</summary>
public sealed record Tabpage(NvimHandle Handle, string Name)
{
    /// <summary>The file name without its folder, as the tab shows it.</summary>
    public string ShortName
    {
        get
        {
            var name = Name.TrimEnd('/', '\\');
            int slash = name.LastIndexOfAny(['/', '\\']);
            // term://… and other URLs keep their whole name past the last slash too.
            return slash >= 0 && slash < name.Length - 1 ? name[(slash + 1)..] : Name;
        }
    }
}

/// <summary>One buffer from <c>tabline_update</c>.</summary>
public sealed record TablineBuffer(NvimHandle Handle, string Name);

/// <summary>
/// What nvim's tabline would show, sent with <c>ext_tabline</c>: the
/// tabpages in order and the current one, and the listed buffers and the
/// current one.
/// </summary>
public sealed record Tabline(
    NvimHandle Current,
    IReadOnlyList<Tabpage> Tabs,
    NvimHandle? CurrentBuffer = null,
    IReadOnlyList<TablineBuffer>? Buffers = null)
{
    /// <summary>Before nvim has sent one.</summary>
    public static readonly Tabline Empty = new(default, []);

    /// <summary>Where the current tabpage is in <see cref="Tabs"/>, or -1.</summary>
    public int CurrentIndex
    {
        get
        {
            for (int i = 0; i < Tabs.Count; i++)
                if (Tabs[i].Handle == Current) return i;
            return -1;
        }
    }

    /// <summary>Same tabs, names and current tab. Records compare lists by reference, so this compares them item by item.</summary>
    public bool SameTabs(Tabline other) => Current == other.Current && Tabs.SequenceEqual(other.Tabs);
}

/// <summary>
/// The commands the tab strip sends. Each is typed as a &lt;Cmd&gt; mapping,
/// so it works in any mode and an error shows in nvim like a typed command's.
/// Tabs are named by handle, not number, so a tab opened or closed in the
/// meantime can't make one act on the wrong tab.
/// </summary>
public static class TablineCommands
{
    /// <summary>Makes the tab current.</summary>
    public static string Select(NvimHandle tab) =>
        $"<Cmd>lua vim.api.nvim_set_current_tabpage({tab.Id})<CR>";

    /// <summary>:tabclose on the tab, which may be a background one.</summary>
    public static string Close(NvimHandle tab) =>
        $"<Cmd>execute nvim_tabpage_get_number({tab.Id}) .. 'tabclose'<CR>";

    /// <summary>:tabnew, after the current tab.</summary>
    public static string New() => "<Cmd>tabnew<CR>";

    /// <summary>
    /// Moves the tab at <paramref name="from"/> to <paramref name="to"/>
    /// (both counted from 0) and keeps the current tab current.
    /// <c>:tabmove N</c> counts N before the move, so a move to the right goes
    /// after tab <c>to + 1</c>.
    /// </summary>
    public static string? Move(NvimHandle tab, int from, int to)
    {
        if (from == to) return null;
        int n = to < from ? to : to + 1;
        return "<Cmd>lua local c = vim.api.nvim_get_current_tabpage() "
            + $"vim.api.nvim_set_current_tabpage({tab.Id}) vim.cmd('{n}tabmove') "
            + "vim.api.nvim_set_current_tabpage(c)<CR>";
    }
}
