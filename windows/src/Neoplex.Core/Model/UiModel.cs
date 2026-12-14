using System.Globalization;
using System.Text;
using Neoplex.Core.MsgPack;
using Neoplex.Core.Redraw;

namespace Neoplex.Core.Model;

public readonly record struct DefaultColors(uint Foreground, uint Background, uint Special)
{
    /// <summary>What nvim reports before any colorscheme on a dark background.</summary>
    public static readonly DefaultColors Initial = new(0xFFFFFF, 0x000000, 0xFF0000);
}

public readonly record struct CursorPosition(int Grid, int Row, int Col);

/// <summary>
/// The UI state nvim has described so far: grids, highlights, cursor and modes.
/// Port of the Mac app's <c>Model</c>.
/// </summary>
/// <remarks>
/// The Mac model is a value type; here <see cref="Snapshot"/> makes the
/// frozen copy. Apply a whole redraw batch (ending with <c>flush</c>) before
/// taking a snapshot for the renderer; it must never see a half-applied batch.
/// </remarks>
public sealed class UiModel
{
    private readonly Dictionary<int, Grid> _grids = [];
    // These three rarely change after startup, so a snapshot shares them with
    // the model. The first write after a snapshot copies the dictionary first.
    private Dictionary<int, HighlightAttributes> _highlights = [];
    private Dictionary<string, int> _highlightGroups = [];
    private Dictionary<string, MsgPackValue> _options = [];
    private bool _highlightsShared, _highlightGroupsShared, _optionsShared;

    // Parsed guifont, cleared when nvim sets guifont again.
    private GuiFont? _guiFont;

    /// <summary>Grids by id. Only grid 1 exists until multigrid (W9).</summary>
    public IReadOnlyDictionary<int, Grid> Grids => _grids;
    /// <summary>Highlight attributes by hl id. Id 0 is the defaults and is never defined.</summary>
    public IReadOnlyDictionary<int, HighlightAttributes> Highlights => _highlights;
    public IReadOnlyDictionary<string, int> HighlightGroups => _highlightGroups;
    /// <summary>UI options from <c>option_set</c> (guifont, linespace, …).</summary>
    public IReadOnlyDictionary<string, MsgPackValue> Options => _options;

    /// <summary><c>guifont</c> as nvim last set it. Empty until nvim sends it.</summary>
    public GuiFont GuiFont => _guiFont ??= GuiFont.Parse(_options.GetValueOrDefault("guifont")?.StringValue ?? "");

    /// <summary><c>linespace</c>: extra points between rows. 0 until nvim sends it.</summary>
    public int Linespace => _options.GetValueOrDefault("linespace")?.IntValue ?? 0;

    public DefaultColors DefaultColors { get; private set; } = DefaultColors.Initial;
    public CursorPosition Cursor { get; private set; } = new(1, 0, 0);
    public bool CursorStyleEnabled { get; private set; }
    public IReadOnlyList<ModeInfo> ModeInfo { get; private set; } = [];
    public string Mode { get; private set; } = "normal";
    public int ModeIndex { get; private set; }
    public string Title { get; private set; } = "";
    public bool Busy { get; private set; }
    public bool MouseEnabled { get; private set; }
    /// <summary>nvim's tabpages and buffers, with <c>ext_tabline</c>. Not part of the text snapshot.</summary>
    public Tabline Tabline { get; private set; } = Tabline.Empty;
    /// <summary>How many <c>flush</c> events have been applied.</summary>
    public int FlushCount { get; private set; }

    public HighlightAttributes Attributes(int hlId) =>
        _highlights.TryGetValue(hlId, out var a) ? a : HighlightAttributes.Empty;

    /// <summary>
    /// A frozen copy. Grid rows and the highlight and option tables are shared
    /// copy-on-write, so this is cheap.
    /// </summary>
    public UiModel Snapshot()
    {
        var copy = new UiModel
        {
            DefaultColors = DefaultColors,
            Cursor = Cursor,
            CursorStyleEnabled = CursorStyleEnabled,
            ModeInfo = ModeInfo,
            Mode = Mode,
            ModeIndex = ModeIndex,
            Title = Title,
            Busy = Busy,
            MouseEnabled = MouseEnabled,
            Tabline = Tabline,
            FlushCount = FlushCount,
            _highlights = _highlights,
            _highlightGroups = _highlightGroups,
            _options = _options,
            // Both sides are marked, so a write to either one copies first.
            _highlightsShared = true,
            _highlightGroupsShared = true,
            _optionsShared = true,
            _guiFont = GuiFont,
        };
        _highlightsShared = _highlightGroupsShared = _optionsShared = true;
        foreach (var (id, grid) in _grids) copy._grids[id] = grid.Clone();
        return copy;
    }

    /// <summary>True when the two models hold the same highlight table instance. For tests.</summary>
    internal bool SharesHighlightsWith(UiModel other) => ReferenceEquals(_highlights, other._highlights);

    // Copies the dictionary if a snapshot shares it, so the write doesn't reach the snapshot.
    private static Dictionary<TKey, TValue> Owned<TKey, TValue>(ref Dictionary<TKey, TValue> dictionary, ref bool shared)
        where TKey : notnull
    {
        if (shared)
        {
            dictionary = new Dictionary<TKey, TValue>(dictionary);
            shared = false;
        }
        return dictionary;
    }

    public void Apply(IEnumerable<RedrawEvent> events)
    {
        foreach (var e in events) Apply(e);
    }

    public void Apply(RedrawEvent e)
    {
        switch (e)
        {
            case RedrawEvent.GridResize r:
                if (_grids.TryGetValue(r.Grid, out var grid)) grid.Resize(r.Width, r.Height);
                else _grids[r.Grid] = new Grid(r.Grid, r.Width, r.Height);
                break;
            case RedrawEvent.GridClear c:
                if (_grids.TryGetValue(c.Grid, out var cg)) cg.Clear();
                break;
            case RedrawEvent.GridDestroy d:
                _grids.Remove(d.Grid);
                break;
            case RedrawEvent.GridCursorGoto g:
                Cursor = new CursorPosition(g.Grid, g.Row, g.Col);
                break;
            case RedrawEvent.GridLine l:
                if (_grids.TryGetValue(l.Grid, out var lg)) lg.SetLine(l.Row, l.ColStart, l.Cells);
                break;
            case RedrawEvent.GridScroll s:
                if (_grids.TryGetValue(s.Grid, out var sg)) sg.Scroll(s.Top, s.Bottom, s.Left, s.Right, s.Rows);
                break;

            case RedrawEvent.DefaultColorsSet d:
                var initial = DefaultColors.Initial;
                DefaultColors = new DefaultColors(
                    d.Foreground ?? initial.Foreground,
                    d.Background ?? initial.Background,
                    d.Special ?? initial.Special);
                break;
            case RedrawEvent.HlAttrDefine h:
                Owned(ref _highlights, ref _highlightsShared)[h.Id] = h.Attributes;
                break;
            case RedrawEvent.HlGroupSet hg:
                Owned(ref _highlightGroups, ref _highlightGroupsShared)[hg.Name] = hg.Id;
                break;

            case RedrawEvent.ModeInfoSet m:
                CursorStyleEnabled = m.CursorStyleEnabled;
                ModeInfo = m.Modes;
                break;
            case RedrawEvent.ModeChange mc:
                Mode = mc.Mode;
                ModeIndex = mc.Index;
                break;
            case RedrawEvent.OptionSet o:
                Owned(ref _options, ref _optionsShared)[o.Name] = o.Value;
                if (o.Name == "guifont") _guiFont = null;
                break;
            case RedrawEvent.SetTitle t:
                Title = t.Title;
                break;
            case RedrawEvent.Simple { Name: "busy_start" }:
                Busy = true;
                break;
            case RedrawEvent.Simple { Name: "busy_stop" }:
                Busy = false;
                break;
            case RedrawEvent.Simple { Name: "mouse_on" }:
                MouseEnabled = true;
                break;
            case RedrawEvent.Simple { Name: "mouse_off" }:
                MouseEnabled = false;
                break;
            case RedrawEvent.TablineUpdate t:
                Tabline = t.Tabline;
                break;
            case RedrawEvent.Flush:
                FlushCount++;
                break;

            // No model state, as in the Mac app's Model.apply. Listed so that ignoring
            // them is a choice: the text snapshot must match the Mac app's.
            case RedrawEvent.SetIcon or RedrawEvent.Chdir or RedrawEvent.Simple
                or RedrawEvent.Restart or RedrawEvent.Connect or RedrawEvent.Unknown or RedrawEvent.Malformed:
                break;
        }
    }

    /// <summary>The cursor style for the current mode.</summary>
    public CursorStyle CursorStyle =>
        CursorStyleEnabled && ModeIndex >= 0 && ModeIndex < ModeInfo.Count
            ? CursorStyle.From(ModeInfo[ModeIndex])
            : CursorStyle.Block;

    // MARK: Text snapshot (must match the Mac app's byte for byte; docs/windows.md, Conformance)

    /// <summary>
    /// A plain-text picture of the model, for replay tests. Each grid prints
    /// as its rows of text between | bars, with the cursor marked on its row.
    /// Below the text, every row with a non-default highlight lists its runs
    /// as hl×count. Then the highlight table, by id, for ids the grids use.
    /// </summary>
    public string TextSnapshot(bool highlightTable = true)
    {
        var sb = new StringBuilder();
        sb.Append($"cursor grid={Cursor.Grid} row={Cursor.Row} col={Cursor.Col} mode={Mode}\n");
        sb.Append($"colors fg=#{Hex(DefaultColors.Foreground)} bg=#{Hex(DefaultColors.Background)} sp=#{Hex(DefaultColors.Special)}\n");

        foreach (var id in _grids.Keys.Order())
        {
            var grid = _grids[id];
            sb.Append($"grid {id} {grid.Width}x{grid.Height}\n");
            for (int r = 0; r < grid.Height; r++)
            {
                sb.Append('|');
                foreach (var cell in grid.Rows[r]) sb.Append(cell.Text);
                sb.Append('|');
                if (Cursor.Grid == id && Cursor.Row == r) sb.Append(" <");
                sb.Append('\n');
            }
            for (int r = 0; r < grid.Height; r++)
            {
                var runs = new List<(int Id, int Count)>();
                foreach (var cell in grid.Rows[r])
                {
                    if (runs.Count > 0 && runs[^1].Id == cell.HlId) runs[^1] = (cell.HlId, runs[^1].Count + 1);
                    else runs.Add((cell.HlId, 1));
                }
                if (runs.Count == 1 && runs[0].Id == 0) continue;
                sb.Append($"hl {r}: ").AppendJoin(' ', runs.Select(x => $"{x.Id}×{x.Count}")).Append('\n');
            }
        }

        if (highlightTable)
        {
            var used = new HashSet<int>(_grids.Values.SelectMany(g => g.Rows.SelectMany(row => row.Select(c => c.HlId))));
            foreach (var id in _highlights.Keys.Order())
                if (used.Contains(id)) sb.Append($"attr {id}: {Describe(_highlights[id])}\n");
        }
        return sb.ToString();
    }

    internal static string Describe(HighlightAttributes a)
    {
        var parts = new List<string>();
        if (a.Foreground is uint fg) parts.Add("fg=#" + Hex(fg));
        if (a.Background is uint bg) parts.Add("bg=#" + Hex(bg));
        if (a.Special is uint sp) parts.Add("sp=#" + Hex(sp));
        if (a.Bold) parts.Add("bold");
        if (a.Italic) parts.Add("italic");
        if (a.Reverse) parts.Add("reverse");
        if (a.Strikethrough) parts.Add("strikethrough");
        if (a.Underline is UnderlineStyle u) parts.Add(u.ToString().ToLowerInvariant());
        return parts.Count == 0 ? "(default)" : string.Join(' ', parts);
    }

    internal static string Hex(uint color) => color.ToString("x", CultureInfo.InvariantCulture).PadLeft(6, '0');
}
