using Neoplex.Core.Model;
using Neoplex.Core.MsgPack;
using Neoplex.Core.Nvim;
using Neoplex.Core.Redraw;
using V = Neoplex.Core.MsgPack.MsgPackValue;

namespace Neoplex.Core.Tests;

public class MultigridTests
{
    private static V Win(long id) => new NvimHandle(NvimHandleKind.Window, id).ToMsgPack();

    [Fact]
    public void DecodesWindowEvents()
    {
        var pos = Assert.IsType<RedrawEvent.WinPos>(RedrawEvent.Decode("win_pos", [V.Int(2), Win(1000), V.Int(1), V.Int(3), V.Int(40), V.Int(10)]));
        Assert.Equal(new RedrawEvent.WinPos(2, new NvimHandle(NvimHandleKind.Window, 1000), 1, 3, 40, 10), pos);

        var f = Assert.IsType<RedrawEvent.WinFloatPos>(RedrawEvent.Decode("win_float_pos",
            [V.Int(4), Win(1001), "SW", V.Int(2), V.Float(5.5), V.Int(7), true, V.Int(50), V.Int(1), V.Int(3), V.Int(9)]));
        Assert.Equal(("SW", 2, 5.5, 7.0, 3, 9), (f.Anchor, f.AnchorGrid, f.AnchorRow, f.AnchorCol, f.ScreenRow, f.ScreenCol));

        var v = Assert.IsType<RedrawEvent.WinViewport>(RedrawEvent.Decode("win_viewport",
            [V.Int(2), Win(1000), V.Int(5), V.Int(15), V.Int(6), V.Int(0), V.Int(100), V.Int(-3)]));
        Assert.Equal(-3, v.ScrollDelta);
        Assert.IsType<RedrawEvent.WinViewportMargins>(RedrawEvent.Decode("win_viewport_margins",
            [V.Int(2), Win(1000), V.Int(1), V.Int(0), V.Int(0), V.Int(0)]));
        Assert.IsType<RedrawEvent.WinHide>(RedrawEvent.Decode("win_hide", [V.Int(2)]));
        Assert.IsType<RedrawEvent.MsgSetPos>(RedrawEvent.Decode("msg_set_pos", [V.Int(3), V.Int(8), false, "", V.Int(200), V.Int(5)]));
        Assert.IsType<RedrawEvent.Malformed>(RedrawEvent.Decode("win_pos", [V.Int(2)]));
    }

    private static UiModel TwoSplits()
    {
        var m = new UiModel();
        m.Apply(new RedrawEvent.GridResize(1, 20, 6));
        m.Apply(new RedrawEvent.GridResize(2, 9, 5));
        m.Apply(new RedrawEvent.GridResize(3, 10, 5));
        m.Apply(new RedrawEvent.WinPos(2, null, 0, 0, 9, 5));
        m.Apply(new RedrawEvent.WinPos(3, null, 0, 10, 10, 5));
        return m;
    }

    [Fact]
    public void SplitsDrawOverGridOneAndTakeTheMouse()
    {
        var m = TwoSplits();
        Assert.Equal([1, 2, 3], m.DrawOrder().Select(r => r.Grid));
        Assert.Equal((3, 2, 4), m.GridAt(2, 14));
        // The separator column and the statusline row belong to grid 1.
        Assert.Equal((1, 2, 9), m.GridAt(2, 9));
        Assert.Equal((1, 5, 3), m.GridAt(5, 3));

        m.Apply(new RedrawEvent.GridCursorGoto(3, 1, 2));
        Assert.Equal((1, 12), m.ScreenCursor);

        m.Apply(new RedrawEvent.WinHide(3));
        Assert.Equal([1, 2], m.DrawOrder().Select(r => r.Grid));
        Assert.Null(m.ScreenCursor);
    }

    [Fact]
    public void FloatsDrawInCompositionOrderAndCanBePlacedFromTheirAnchor()
    {
        var m = TwoSplits();
        m.Apply(new RedrawEvent.GridResize(4, 4, 2));
        m.Apply(new RedrawEvent.GridResize(5, 3, 1));
        m.Apply(new RedrawEvent.WinFloatPos(4, null, "NW", 1, 0, 0, true, 50, 2, 1, 1));
        // nvim left this one to the UI: its bottom-right corner at row 3, col 15 of grid 3.
        m.Apply(new RedrawEvent.WinFloatPos(5, null, "SE", 3, 3, 15, false, 50, 1, null, null));
        Assert.Equal([1, 2, 3, 5, 4], m.DrawOrder().Select(r => r.Grid));
        // Grid 3 starts at col 10, so the corner is at col 25, pulled back onto the 20-column screen.
        Assert.Equal((2, 17), m.Origin(5));
        // Grid 5 takes no mouse; grid 4 does.
        Assert.Equal((3, 2, 7), m.GridAt(2, 17));
        Assert.Equal((4, 1, 0), m.GridAt(2, 1));
    }

    [Fact]
    public void EachScrollGoesToOneSnapshot()
    {
        var m = TwoSplits();
        m.Apply(new RedrawEvent.WinViewport(2, null, 3, 8, 3, 0, 100, 2));
        m.Apply(new RedrawEvent.WinViewport(2, null, 4, 9, 4, 0, 100, 1));
        Assert.Equal(3, m.Snapshot().ScrollDeltas[2]);
        Assert.Empty(m.Snapshot().ScrollDeltas);
    }

    private static Cell[] Row(string text) => [.. text.Select(c => new Cell(c.ToString(), 0))];
    private static string Text(Cell[]? row) => row is null ? "" : string.Concat(row.Select(c => c.Text));

    [Fact]
    public void AScrollKeepsTheOldRowsAndSpringsBack()
    {
        var a = new ScrollAnimation();
        // Four rows a b c d scroll down two lines: the grid now shows c d e f.
        a.Scroll(2, [Row("a"), Row("b"), Row("c"), Row("d")], animate: true);
        Assert.Equal(2, a.Offset);
        Assert.Equal("a", Text(a.Line(-2)));
        Assert.Equal("b", Text(a.Line(-1)));
        Assert.Null(a.Line(0));
        Assert.Equal((-2, 2), a.Visible());

        // Mid-animation, one more line: everything moves up one more row, and the offset grows by one.
        while (a.Offset > 1) a.Step(1 / 120.0);
        a.Scroll(1, [Row("c"), Row("d"), Row("e"), Row("f")], animate: true);
        Assert.InRange(a.Offset, 1.9, 2.01);
        Assert.Equal("a", Text(a.Line(-3)));
        Assert.Equal("b", Text(a.Line(-2)));
        Assert.Equal("c", Text(a.Line(-1)));

        for (int i = 0; i < 600 && a.Step(1 / 60.0); i++) { }
        Assert.Equal(0, a.Offset);
        Assert.Null(a.Line(-1));
    }

    [Fact]
    public void AJumpOfManyScreensAnimatesOneScreen()
    {
        var a = new ScrollAnimation();
        a.Scroll(-500, [Row("a"), Row("b"), Row("c")], animate: true);
        Assert.Equal(-3, a.Offset);
        Assert.Equal("a", Text(a.Line(3)));
        Assert.Equal("c", Text(a.Line(5)));
    }

    [Fact]
    public void WithoutAnimationTheViewJumps()
    {
        var a = new ScrollAnimation();
        a.Scroll(2, [Row("a"), Row("b")], animate: false);
        Assert.False(a.IsMoving);
        Assert.Null(a.Line(-1));
    }

    /// <summary>Against nvim: windows get their own grids, and scrolling reports scroll_delta.</summary>
    [Fact]
    public async Task NvimSendsWindowGridsAndScrollDeltas()
    {
        var nvim = NvimLocator.Find();
        Assert.SkipWhen(nvim is null, "no nvim on PATH");
        var cancel = TestContext.Current.CancellationToken;

        using var client = new NvimClient(new NvimClient.Options
        {
            Spec = new(HostId.Windows, "", nvim),
            Columns = 40,
            Rows = 12,
            ExtraArguments = ["--clean", "-n"],
            AllowOlderNvim = true,
            ExtMultigrid = true,
            ExtMessages = true,
        });
        var model = new UiModel();
        var deltas = new List<(int Grid, int Delta)>();
        var flushed = new SemaphoreSlim(0);
        client.Redraw += batch =>
        {
            lock (model)
            {
                model.Apply(batch);
                foreach (var (grid, delta) in model.Snapshot().ScrollDeltas) deltas.Add((grid, delta));
            }
            flushed.Release();
        };
        await client.StartAsync();

        async Task<bool> Until(Func<UiModel, bool> done)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                lock (model) if (done(model)) return true;
                await flushed.WaitAsync(TimeSpan.FromSeconds(1), cancel);
            }
            return false;
        }

        client.Input("<Cmd>call setline(1, map(range(1, 200), 'string(v:val)'))<CR>");
        Assert.True(await Until(m => m.Windows.Values.Any(w => w.Kind == WindowKind.Split)
            && m.Grids.TryGetValue(m.Windows.Keys.First(), out var g) && g.Rows[1][0].Text == "2"));
        int grid;
        lock (model)
        {
            var w = Assert.Single(model.Windows.Values);
            grid = w.Grid;
            Assert.NotEqual(1, grid);
            Assert.Equal((0, 0), (w.Row, w.Col));
            Assert.Equal(40, model.Grids[grid].Width);
            // The window's grid has the text; nvim's statusline is not in it.
            Assert.True(model.Grids[grid].Height <= 11);
            deltas.Clear();
        }

        client.Input("<C-e>");
        Assert.True(await Until(_ => deltas.Count > 0));
        lock (model) Assert.Equal([(grid, 1)], deltas);

        client.Input("<C-d>");
        Assert.True(await Until(_ => deltas.Count > 1));
        lock (model) Assert.True(deltas[1].Delta > 1);

        // Two windows side by side, both shown, one per grid.
        client.Input("<Cmd>vsplit<CR>");
        Assert.True(await Until(m => m.Windows.Values.Count(w => !w.Hidden) == 2));
        lock (model)
        {
            var order = model.DrawOrder();
            Assert.Equal(3, order.Count);
            var right = order.MaxBy(r => r.Col);
            Assert.True(right.Col > 0);
            // A click in the right window lands there.
            var hit = model.GridAt(2, right.Col + 1);
            Assert.Equal(right.Grid, hit.Grid);
        }

        client.Terminate();
    }
}
