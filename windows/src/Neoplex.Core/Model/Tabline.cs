using Neoplex.Core.MsgPack;

namespace Neoplex.Core.Model;

/// <summary>One tabpage from <c>tabline_update</c>: its handle and the name of the buffer in its current window.</summary>
public sealed record Tabpage(NvimHandle Handle, string Name)
{
    /// <summary>The file name without its folder.</summary>
    public string ShortName => Tabline.ShortName(Name);
}

/// <summary>One buffer from <c>tabline_update</c>.</summary>
public sealed record TablineBuffer(NvimHandle Handle, string Name)
{
    /// <summary>The file name without its folder, as the buffer's tab shows it.</summary>
    public string ShortName => Tabline.ShortName(Name);
}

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

    /// <summary>Same buffers, names and current buffer. Records compare lists by reference, so this compares them item by item.</summary>
    public bool SameBuffers(Tabline other) =>
        CurrentBuffer == other.CurrentBuffer && (Buffers ?? []).SequenceEqual(other.Buffers ?? []);

    /// <summary>A name without its folder. URLs such as term://… keep everything past the last slash too.</summary>
    public static string ShortName(string name)
    {
        var trimmed = name.TrimEnd('/', '\\');
        int slash = trimmed.LastIndexOfAny(['/', '\\']);
        return slash >= 0 && slash < trimmed.Length - 1 ? trimmed[(slash + 1)..] : name;
    }
}

/// <summary>
/// The commands the buffer tabs send. Each is typed as a &lt;Cmd&gt; mapping,
/// so it works in any mode and an error shows in nvim like a typed command's.
/// Buffers are named by number, so one opened or closed in the meantime
/// can't make a tab act on the wrong buffer.
/// </summary>
public static class BufferCommands
{
    /// <summary>Shows the buffer in the current window.</summary>
    public static string Select(NvimHandle buffer) => $"<Cmd>buffer {buffer.Id}<CR>";

    /// <summary>
    /// :bdelete on the buffer; nvim refuses one with unsaved changes and says so.
    /// Deleting a buffer that isn't shown doesn't redraw the tabline, so this asks for it.
    /// </summary>
    public static string Close(NvimHandle buffer) => $"<Cmd>bdelete {buffer.Id} | redrawtabline<CR>";

    /// <summary>:enew, an empty buffer in the current window.</summary>
    public static string New() => "<Cmd>enew<CR>";
}
