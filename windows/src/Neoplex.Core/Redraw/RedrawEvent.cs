using System.Collections.Frozen;
using Neoplex.Core.Model;
using Neoplex.Core.MsgPack;

namespace Neoplex.Core.Redraw;

/// <summary>One cell entry from <c>grid_line</c>. A null hl id means "same as the previous cell".</summary>
public readonly record struct GridLineCell(string Text, int? HlId = null, int RepeatCount = 1);

public enum UnderlineStyle { Underline, Undercurl, Underdouble, Underdotted, Underdashed }

/// <summary>The <c>rgb_attr</c> map of <c>hl_attr_define</c>. Null colors mean "use the default".</summary>
public sealed record HighlightAttributes
{
    public static readonly HighlightAttributes Empty = new();

    public uint? Foreground { get; init; }
    public uint? Background { get; init; }
    public uint? Special { get; init; }
    public bool Reverse { get; init; }
    public bool Italic { get; init; }
    public bool Bold { get; init; }
    public bool Strikethrough { get; init; }
    public UnderlineStyle? Underline { get; init; }
    public int? Blend { get; init; }
    public string? Url { get; init; }

    internal static HighlightAttributes From(MsgPackValue map)
    {
        uint? Color(string key) => map[key]?.Int64Value is long l ? unchecked((uint)l) : null;
        // nvim sends at most one underline style.
        UnderlineStyle? underline = null;
        foreach (var (key, style) in UnderlineKeys)
            if (map[key]?.BoolValue == true) { underline = style; break; }
        return new HighlightAttributes
        {
            Foreground = Color("foreground"),
            Background = Color("background"),
            Special = Color("special"),
            Reverse = map["reverse"]?.BoolValue ?? false,
            Italic = map["italic"]?.BoolValue ?? false,
            Bold = map["bold"]?.BoolValue ?? false,
            Strikethrough = map["strikethrough"]?.BoolValue ?? false,
            Underline = underline,
            Blend = map["blend"]?.IntValue,
            Url = map["url"]?.StringValue,
        };
    }

    internal static readonly (string Key, UnderlineStyle Style)[] UnderlineKeys =
    [
        ("underline", UnderlineStyle.Underline),
        ("undercurl", UnderlineStyle.Undercurl),
        ("underdouble", UnderlineStyle.Underdouble),
        ("underdotted", UnderlineStyle.Underdotted),
        ("underdashed", UnderlineStyle.Underdashed),
    ];
}

public enum CursorShape { Block, Horizontal, Vertical }

/// <summary>One entry of <c>mode_info_set</c>. Fields nvim leaves out stay null.</summary>
public sealed record ModeInfo
{
    public string? Name { get; init; }
    public string? ShortName { get; init; }
    public CursorShape? CursorShape { get; init; }
    public int? CellPercentage { get; init; }
    public int? BlinkWait { get; init; }
    public int? BlinkOn { get; init; }
    public int? BlinkOff { get; init; }
    public int? AttrId { get; init; }
    public int? MouseShape { get; init; }

    internal static ModeInfo From(MsgPackValue map) => new()
    {
        Name = map["name"]?.StringValue,
        ShortName = map["short_name"]?.StringValue,
        CursorShape = map["cursor_shape"]?.StringValue switch
        {
            "block" => Redraw.CursorShape.Block,
            "horizontal" => Redraw.CursorShape.Horizontal,
            "vertical" => Redraw.CursorShape.Vertical,
            _ => null,
        },
        CellPercentage = map["cell_percentage"]?.IntValue,
        BlinkWait = map["blinkwait"]?.IntValue,
        BlinkOn = map["blinkon"]?.IntValue,
        BlinkOff = map["blinkoff"]?.IntValue,
        AttrId = map["attr_id"]?.IntValue,
        MouseShape = map["mouse_shape"]?.IntValue,
    };
}

/// <summary>
/// A typed event from a <c>redraw</c> notification. See nvim's <c>:h ui-events</c>.
/// </summary>
/// <remarks>
/// Events the GUI doesn't handle yet decode as <see cref="Unknown"/>, so a
/// newer nvim never breaks decoding. Events whose arguments don't match the
/// expected shape decode as <see cref="Malformed"/>.
/// </remarks>
public closed record RedrawEvent
{
    // Global
    public sealed record ModeInfoSet(bool CursorStyleEnabled, IReadOnlyList<ModeInfo> Modes) : RedrawEvent;
    public sealed record ModeChange(string Mode, int Index) : RedrawEvent;
    public sealed record OptionSet(string Name, MsgPackValue Value) : RedrawEvent;
    public sealed record SetTitle(string Title) : RedrawEvent;
    public sealed record SetIcon(string Icon) : RedrawEvent;
    public sealed record Chdir(string Path) : RedrawEvent;
    /// <summary>Argument-less events: mouse_on, busy_start, bell, …</summary>
    public sealed record Simple(string Name) : RedrawEvent;
    public sealed record Flush : RedrawEvent { public static readonly Flush Instance = new(); }

    // UI lifecycle (0.12+): asks the UI to attach somewhere else; not followed by a flush.
    public sealed record Restart(string Address, MsgPackValue ChanConfig) : RedrawEvent;
    public sealed record Connect(string Address) : RedrawEvent;

    // Highlights. A null color is one nvim sent as -1: use the built-in default.
    public sealed record DefaultColorsSet(uint? Foreground, uint? Background, uint? Special) : RedrawEvent;
    public sealed record HlAttrDefine(int Id, HighlightAttributes Attributes) : RedrawEvent;
    public sealed record HlGroupSet(string Name, int Id) : RedrawEvent;

    // Grid (ext_linegrid)
    public sealed record GridResize(int Grid, int Width, int Height) : RedrawEvent;
    public sealed record GridClear(int Grid) : RedrawEvent;
    public sealed record GridDestroy(int Grid) : RedrawEvent;
    public sealed record GridCursorGoto(int Grid, int Row, int Col) : RedrawEvent;
    public sealed record GridLine(int Grid, int Row, int ColStart, GridLineCell[] Cells, bool Wrap) : RedrawEvent;
    public sealed record GridScroll(int Grid, int Top, int Bottom, int Left, int Right, int Rows) : RedrawEvent;

    // Tabline (ext_tabline)
    public sealed record TablineUpdate(Tabline Tabline) : RedrawEvent;

    public sealed record Unknown(string Name, IReadOnlyList<MsgPackValue> Args) : RedrawEvent;
    public sealed record Malformed(string Name, IReadOnlyList<MsgPackValue> Args) : RedrawEvent;

    private static readonly FrozenSet<string> SimpleNames = FrozenSet.Create(
        "mouse_on", "mouse_off", "busy_start", "busy_stop", "bell", "visual_bell", "suspend", "update_menu");

    /// <summary>
    /// Decodes the params of a <c>redraw</c> notification: a list of batches
    /// <c>[name, args1, args2, ...]</c>, where each args is one call of that event.
    /// </summary>
    public static List<RedrawEvent> Decode(IReadOnlyList<MsgPackValue> redrawParams)
    {
        List<RedrawEvent> events = [with(capacity: redrawParams.Count)];
        foreach (var batch in redrawParams)
        {
            if (!batch.TryGetArray(out var items) || items.Length == 0 || items[0].StringValue is not string name) continue;
            for (int i = 1; i < items.Length; i++)
                events.Add(DecodeCall(name, items[i].ArrayItems ?? []));
        }
        return events;
    }

    /// <summary>Decodes one call of one event.</summary>
    public static RedrawEvent Decode(string name, IReadOnlyList<MsgPackValue> args) =>
        DecodeCall(name, args as MsgPackValue[] ?? [.. args]);

    // Takes the array itself so every index below is a plain array access.
    private static RedrawEvent DecodeCall(string name, MsgPackValue[] a)
    {
        MsgPackValue? At(int i) => i < a.Length ? a[i] : null;
        int? Int(int i) => At(i)?.IntValue;
        string? Str(int i) => At(i)?.StringValue;
        Malformed Bad() => new(name, a);

        switch (name)
        {
            case "mode_info_set":
                if (At(0)?.BoolValue is not bool enabled || At(1)?.ArrayValue is not { } modes) return Bad();
                return new ModeInfoSet(enabled, modes.Select(ModeInfo.From).ToArray());
            case "mode_change":
                return Str(0) is string mode && Int(1) is int index ? new ModeChange(mode, index) : Bad();
            case "option_set":
                return Str(0) is string opt && At(1) is { } value ? new OptionSet(opt, value) : Bad();
            case "set_title":
                return Str(0) is string title ? new SetTitle(title) : Bad();
            case "set_icon":
                return Str(0) is string icon ? new SetIcon(icon) : Bad();
            case "chdir":
                return Str(0) is string path ? new Chdir(path) : Bad();
            case "flush":
                return Flush.Instance;
            case "restart":
                return Str(0) is string raddr ? new Restart(raddr, At(1) ?? MsgPackValue.EmptyMap) : Bad();
            case "connect":
                return Str(0) is string caddr ? new Connect(caddr) : Bad();

            case "default_colors_set":
                if (At(0)?.Int64Value is not long fg || At(1)?.Int64Value is not long bg || At(2)?.Int64Value is not long sp)
                    return Bad();
                // nvim sends -1 for a color that is not set, e.g. after `:hi clear Normal`.
                static uint? Color(long v) => v < 0 ? null : unchecked((uint)v);
                return new DefaultColorsSet(Color(fg), Color(bg), Color(sp));
            case "hl_attr_define":
                if (Int(0) is not int id || At(1) is not { Kind: MsgPackKind.Map } rgb) return Bad();
                return new HlAttrDefine(id, HighlightAttributes.From(rgb));
            case "hl_group_set":
                return Str(0) is string group && Int(1) is int gid ? new HlGroupSet(group, gid) : Bad();

            case "grid_resize":
                return Int(0) is int g && Int(1) is int w && Int(2) is int h ? new GridResize(g, w, h) : Bad();
            case "grid_clear":
                return Int(0) is int cg ? new GridClear(cg) : Bad();
            case "grid_destroy":
                return Int(0) is int dg ? new GridDestroy(dg) : Bad();
            case "grid_cursor_goto":
                return Int(0) is int pg && Int(1) is int row && Int(2) is int col ? new GridCursorGoto(pg, row, col) : Bad();
            case "grid_scroll":
                if (Int(0) is not int sg || Int(1) is not int top || Int(2) is not int bot || Int(3) is not int left
                    || Int(4) is not int right || Int(5) is not int rows)
                    return Bad();
                return new GridScroll(sg, top, bot, left, right, rows);
            case "grid_line":
                if (Int(0) is not int lg || Int(1) is not int lrow || Int(2) is not int lcol
                    || At(3) is not { } rawValue || !rawValue.TryGetArray(out var raw))
                    return Bad();
                var cells = new GridLineCell[raw.Length];
                for (int i = 0; i < raw.Length; i++)
                {
                    if (!raw[i].TryGetArray(out var parts) || parts.Length == 0 || parts[0].StringValue is not string text)
                        return Bad();
                    int? hl = parts.Length > 1 ? parts[1].IntValue : null;
                    int repeat = parts.Length > 2 ? parts[2].IntValue ?? 1 : 1;
                    cells[i] = new GridLineCell(text, hl, repeat);
                }
                // The wrap flag was added in nvim 0.10.
                return new GridLine(lg, lrow, lcol, cells, At(4)?.BoolValue ?? false);

            case "tabline_update":
                return DecodeTabline(a) is { } tabline ? new TablineUpdate(tabline) : Bad();

            default:
                return SimpleNames.Contains(name) ? new Simple(name) : new Unknown(name, a);
        }
    }

    /// <summary>
    /// <c>[curtab, tabs, curbuf, buffers]</c>, where tabs is a list of
    /// <c>{tab, name}</c> and buffers a list of <c>{buffer, name}</c>.
    /// </summary>
    private static Tabline? DecodeTabline(MsgPackValue[] a)
    {
        if (a.Length < 2 || !NvimHandle.TryFrom(a[0], out var current) || a[1].ArrayValue is not { } rawTabs) return null;
        var tabs = new List<Tabpage>(rawTabs.Count);
        foreach (var t in rawTabs)
        {
            if (t["tab"] is not { } handle || !NvimHandle.TryFrom(handle, out var tab)) return null;
            tabs.Add(new Tabpage(tab, t["name"]?.StringValue ?? ""));
        }
        NvimHandle? currentBuffer = a.Length > 2 && NvimHandle.TryFrom(a[2], out var cb) ? cb : null;
        var buffers = new List<TablineBuffer>();
        if (a.Length > 3 && a[3].ArrayValue is { } rawBuffers)
            foreach (var b in rawBuffers)
                if (b["buffer"] is { } bh && NvimHandle.TryFrom(bh, out var buffer))
                    buffers.Add(new TablineBuffer(buffer, b["name"]?.StringValue ?? ""));
        return new Tabline(current, tabs, currentBuffer, buffers);
    }
}

/// <summary>
/// Collects redraw events across notifications and hands them out one
/// complete batch at a time, ending at <c>flush</c>.
/// </summary>
/// <remarks>
/// nvim may split one screen update over several <c>redraw</c>
/// notifications. Only at <c>flush</c> is the state consistent enough to show.
/// </remarks>
public sealed class RedrawBatcher
{
    private List<RedrawEvent> _pending = [];

    public int PendingCount => _pending.Count;

    /// <summary>Adds the events of one notification; returns every batch this completed.</summary>
    public List<List<RedrawEvent>> Add(IEnumerable<RedrawEvent> events)
    {
        var batches = new List<List<RedrawEvent>>();
        foreach (var e in events)
        {
            _pending.Add(e);
            if (e is RedrawEvent.Flush)
            {
                batches.Add(_pending);
                _pending = [];
            }
        }
        return batches;
    }
}
