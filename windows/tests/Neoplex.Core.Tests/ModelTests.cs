using Neoplex.Core.Model;
using Neoplex.Core.MsgPack;
using Neoplex.Core.Redraw;
using V = Neoplex.Core.MsgPack.MsgPackValue;

namespace Neoplex.Core.Tests;

public class ModelTests
{
    private static string Row(UiModel m, int row, int grid = 1) => string.Concat(m.Grids[grid].Rows[row].Select(c => c.Text));

    private static GridLineCell C(string text, int? hl = null, int repeat = 1) => new(text, hl, repeat);

    private static RedrawEvent.GridLine Line(int row, int col, params GridLineCell[] cells) => new(1, row, col, cells, false);

    [Fact]
    public void GridLineRepeatsAndCarriesTheHighlight()
    {
        var m = new UiModel();
        m.Apply(new RedrawEvent.GridResize(1, 6, 2));
        m.Apply(Line(0, 0, C("a", 3), C("b"), C(" ", 0, 2)));
        Assert.Equal("ab    ", Row(m, 0));
        Assert.Equal([3, 3, 0, 0, 0, 0], m.Grids[1].Rows[0].Select(c => c.HlId));
    }

    [Fact]
    public void GridLineDropsCellsPastTheEdge()
    {
        var m = new UiModel();
        m.Apply(new RedrawEvent.GridResize(1, 3, 1));
        m.Apply(Line(0, 1, C("x", 1, 10)));
        Assert.Equal(" xx", Row(m, 0));
    }

    [Fact]
    public void ScrollUpAndDown()
    {
        var m = new UiModel();
        m.Apply(new RedrawEvent.GridResize(1, 2, 4));
        for (int r = 0; r < 4; r++) m.Apply(Line(r, 0, C(r.ToString(), 0, 2)));
        m.Apply(new RedrawEvent.GridScroll(1, 0, 4, 0, 2, 1));
        Assert.Equal(["11", "22", "33", "33"], Enumerable.Range(0, 4).Select(r => Row(m, r)));
        m.Apply(new RedrawEvent.GridScroll(1, 0, 4, 0, 2, -2));
        Assert.Equal(["11", "22", "11", "22"], Enumerable.Range(0, 4).Select(r => Row(m, r)));
    }

    [Fact]
    public void PartialWidthScroll()
    {
        var m = new UiModel();
        m.Apply(new RedrawEvent.GridResize(1, 3, 2));
        m.Apply(Line(0, 0, C("a"), C("b"), C("c")));
        m.Apply(Line(1, 0, C("d"), C("e"), C("f")));
        m.Apply(new RedrawEvent.GridScroll(1, 0, 2, 1, 3, 1));
        Assert.Equal("aef", Row(m, 0));
        Assert.Equal("def", Row(m, 1));
    }

    [Fact]
    public void SnapshotsAreFrozen()
    {
        var m = new UiModel();
        m.Apply(new RedrawEvent.GridResize(1, 2, 3));
        m.Apply(Line(0, 0, C("a", 0, 2)));
        m.Apply(Line(1, 0, C("b", 0, 2)));
        var snap = m.Snapshot();

        m.Apply(Line(0, 0, C("z", 0, 2)));
        m.Apply(new RedrawEvent.GridScroll(1, 0, 3, 0, 2, 1));
        m.Apply(Line(0, 0, C("y", 0, 2)));
        m.Apply(new RedrawEvent.GridResize(1, 4, 3));

        Assert.Equal(["aa", "bb", "  "], Enumerable.Range(0, 3).Select(r => Row(snap, r)));
        Assert.Equal(["yy  ", "    ", "    "], Enumerable.Range(0, 3).Select(r => Row(m, r)));
    }

    [Fact]
    public void SnapshotDoesNotSeeLaterHighlights()
    {
        var m = new UiModel();
        m.Apply(new RedrawEvent.HlAttrDefine(1, HighlightAttributes.Empty with { Bold = true }));
        var before = m.Snapshot();

        m.Apply(new RedrawEvent.HlAttrDefine(2, HighlightAttributes.Empty with { Italic = true }));
        m.Apply(new RedrawEvent.HlAttrDefine(1, HighlightAttributes.Empty with { Reverse = true }));
        m.Apply(new RedrawEvent.HlGroupSet("Normal", 2));
        m.Apply(new RedrawEvent.OptionSet("linespace", V.Int(3)));

        Assert.Equal([1], before.Highlights.Keys);
        Assert.True(before.Attributes(1).Bold);
        Assert.Empty(before.HighlightGroups);
        Assert.Equal(0, before.Linespace);

        var after = m.Snapshot();
        Assert.Equal([1, 2], after.Highlights.Keys.Order());
        Assert.True(after.Attributes(1).Reverse);
        Assert.Equal(2, after.HighlightGroups["Normal"]);
        Assert.Equal(3, after.Linespace);
    }

    [Fact]
    public void WritingToASnapshotDoesNotReachTheModel()
    {
        var m = new UiModel();
        var snap = m.Snapshot();
        snap.Apply(new RedrawEvent.HlAttrDefine(1, HighlightAttributes.Empty with { Bold = true }));
        Assert.Empty(m.Highlights);
    }

    [Fact]
    public void SnapshotsShareTheHighlightTableUntilItChanges()
    {
        var m = new UiModel();
        m.Apply(new RedrawEvent.HlAttrDefine(1, HighlightAttributes.Empty with { Bold = true }));
        var a = m.Snapshot();
        var b = m.Snapshot();
        Assert.True(a.SharesHighlightsWith(b));

        m.Apply(new RedrawEvent.HlAttrDefine(2, HighlightAttributes.Empty));
        Assert.False(m.SharesHighlightsWith(a));
        Assert.True(a.SharesHighlightsWith(b));
    }

    [Fact]
    public void GuiFontFollowsOptionSet()
    {
        var m = new UiModel();
        m.Apply(new RedrawEvent.OptionSet("guifont", V.String("Consolas:h12")));
        var first = m.Snapshot();
        Assert.Equal(12, first.GuiFont.Size);

        m.Apply(new RedrawEvent.OptionSet("guifont", V.String("Consolas:h16")));
        Assert.Equal(16, m.GuiFont.Size);
        Assert.Equal(16, m.Snapshot().GuiFont.Size);
        Assert.Equal(12, first.GuiFont.Size);
    }

    [Fact]
    public void ResizeKeepsWhatFits()
    {
        var m = new UiModel();
        m.Apply(new RedrawEvent.GridResize(1, 3, 2));
        m.Apply(Line(0, 0, C("a"), C("b"), C("c")));
        m.Apply(new RedrawEvent.GridResize(1, 2, 3));
        Assert.Equal(["ab", "  ", "  "], Enumerable.Range(0, 3).Select(r => Row(m, r)));
    }

    [Fact]
    public void DecodesRedrawParams()
    {
        var events = RedrawEvent.Decode([
            V.Array("grid_resize", V.Array(1, 80, 24)),
            V.Array("grid_line", V.Array(1, 0, 0, V.Array(V.Array("a", 1, 2), V.Array("b")), false)),
            V.Array("default_colors_set", V.Array(0xffffff, -1, 0xff0000, 0, 0)),
            V.Array("hl_attr_define", V.Array(1, V.Map(("foreground", 0x112233), ("undercurl", true)), V.EmptyMap, V.EmptyArray)),
            V.Array("mode_info_set", V.Array(true, V.Array(V.Map(("cursor_shape", "vertical"), ("cell_percentage", 0))))),
            V.Array("some_future_event", V.Array(1)),
            V.Array("grid_cursor_goto", V.Array("bad")),
            V.Array("flush", V.EmptyArray),
        ]);
        Assert.Equal(new RedrawEvent.GridResize(1, 80, 24), events[0]);
        var line = Assert.IsType<RedrawEvent.GridLine>(events[1]);
        Assert.Equal([new GridLineCell("a", 1, 2), new GridLineCell("b")], line.Cells);
        Assert.Equal(new RedrawEvent.DefaultColorsSet(0xffffff, null, 0xff0000), events[2]);
        var hl = Assert.IsType<RedrawEvent.HlAttrDefine>(events[3]);
        Assert.Equal(0x112233u, hl.Attributes.Foreground);
        Assert.Equal(UnderlineStyle.Undercurl, hl.Attributes.Underline);
        Assert.IsType<RedrawEvent.ModeInfoSet>(events[4]);
        Assert.IsType<RedrawEvent.Unknown>(events[5]);
        Assert.IsType<RedrawEvent.Malformed>(events[6]);
        Assert.IsType<RedrawEvent.Flush>(events[7]);
    }

    [Fact]
    public void CursorStyleDefaults()
    {
        var m = new UiModel();
        Assert.Equal(CursorStyle.Block, m.CursorStyle);
        m.Apply(new RedrawEvent.ModeInfoSet(true, [new ModeInfo(), new ModeInfo { CursorShape = CursorShape.Vertical }]));
        m.Apply(new RedrawEvent.ModeChange("insert", 1));
        Assert.Equal(new CursorStyle(CursorShape.Vertical, 25, 0, null), m.CursorStyle);
    }

    [Fact]
    public void BatcherEndsBatchesAtFlush()
    {
        var b = new RedrawBatcher();
        Assert.Empty(b.Add([new RedrawEvent.GridClear(1)]));
        var batches = b.Add([new RedrawEvent.GridClear(1), RedrawEvent.Flush.Instance, new RedrawEvent.GridClear(1)]);
        Assert.Single(batches);
        Assert.Equal(3, batches[0].Count);
        Assert.Equal(1, b.PendingCount);
    }
}
