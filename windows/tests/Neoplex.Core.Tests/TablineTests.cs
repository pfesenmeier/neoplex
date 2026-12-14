using Neoplex.Core.Model;
using Neoplex.Core.MsgPack;
using Neoplex.Core.Nvim;
using Neoplex.Core.Redraw;
using V = Neoplex.Core.MsgPack.MsgPackValue;

namespace Neoplex.Core.Tests;

public class TablineTests
{
    private static NvimHandle Tab(long id) => new(NvimHandleKind.Tabpage, id);
    private static NvimHandle Buf(long id) => new(NvimHandleKind.Buffer, id);

    [Fact]
    public void DecodesTablineUpdate()
    {
        var e = RedrawEvent.Decode("tabline_update", [
            Tab(2).ToMsgPack(),
            V.Array(
                V.Map(("tab", Tab(1).ToMsgPack()), ("name", "src/a.cs")),
                V.Map(("tab", Tab(2).ToMsgPack()), ("name", "[No Name]"))),
            Buf(3).ToMsgPack(),
            V.Array(V.Map(("buffer", Buf(3).ToMsgPack()), ("name", "src/a.cs"))),
        ]);
        var tabline = Assert.IsType<RedrawEvent.TablineUpdate>(e).Tabline;
        Assert.Equal(Tab(2), tabline.Current);
        Assert.Equal([new Tabpage(Tab(1), "src/a.cs"), new Tabpage(Tab(2), "[No Name]")], tabline.Tabs);
        Assert.Equal(1, tabline.CurrentIndex);
        Assert.Equal(Buf(3), tabline.CurrentBuffer);
        Assert.Equal([new TablineBuffer(Buf(3), "src/a.cs")], tabline.Buffers!);
    }

    [Fact]
    public void ATablineWithoutHandlesIsMalformed()
    {
        Assert.IsType<RedrawEvent.Malformed>(RedrawEvent.Decode("tabline_update", [V.Int(1), V.EmptyArray]));
        Assert.IsType<RedrawEvent.Malformed>(RedrawEvent.Decode("tabline_update",
            [Tab(1).ToMsgPack(), V.Array(V.Map(("name", "x")))]));
    }

    [Fact]
    public void TheModelKeepsTheTablineOutOfTheTextSnapshot()
    {
        var m = new UiModel();
        m.Apply(new RedrawEvent.GridResize(1, 3, 1));
        var before = m.TextSnapshot();
        var tabline = new Tabline(Tab(1), [new Tabpage(Tab(1), "a")]);
        m.Apply(new RedrawEvent.TablineUpdate(tabline));
        Assert.Same(tabline, m.Snapshot().Tabline);
        Assert.Equal(before, m.TextSnapshot());
    }

    [Theory]
    [InlineData("C:/src/app/Main.cs", "Main.cs")]
    [InlineData("src\\a.cs", "a.cs")]
    [InlineData("[No Name]", "[No Name]")]
    [InlineData("dir/", "dir/")]
    public void ShortNameDropsTheFolder(string name, string expected) =>
        Assert.Equal(expected, new Tabpage(Tab(1), name).ShortName);

    [Theory]
    // :tabmove N counts N before the move: left goes after tab `to`, right after tab `to + 1`.
    [InlineData(2, 0, 0)]
    [InlineData(2, 1, 1)]
    [InlineData(0, 2, 3)]
    [InlineData(0, 1, 2)]
    public void MoveCountsTabsBeforeTheMove(int from, int to, int n) =>
        Assert.Contains($"vim.cmd('{n}tabmove')", TablineCommands.Move(Tab(7), from, to));

    [Fact]
    public void MovingInPlaceSendsNothing() => Assert.Null(TablineCommands.Move(Tab(7), 1, 1));

    /// <summary>With ext_tabline, nvim sends the tabpages, and the strip's commands open, move, select and close them.</summary>
    [Fact]
    public async Task TheStripsCommandsDriveNvimsTabpages()
    {
        var nvim = NvimLocator.Find();
        Assert.SkipWhen(nvim is null, "no nvim on PATH");
        var cancel = TestContext.Current.CancellationToken;

        using var client = new NvimClient(new NvimClient.Options
        {
            Executable = nvim,
            Columns = 40,
            Rows = 10,
            ExtraArguments = ["--clean", "-n"],
            AllowOlderNvim = true,
            ExtTabline = true,
        });
        var model = new UiModel();
        var flushed = new SemaphoreSlim(0);
        client.Redraw += batch =>
        {
            lock (model) model.Apply(batch);
            flushed.Release();
        };
        await client.StartAsync();

        async Task<Tabline> Until(Func<Tabline, bool> done)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                lock (model) if (done(model.Tabline)) return model.Tabline;
                await flushed.WaitAsync(TimeSpan.FromSeconds(1), cancel);
            }
            lock (model) return model.Tabline;
        }

        var one = await Until(t => t.Tabs.Count == 1);
        Assert.Single(one.Tabs);

        client.Input(TablineCommands.New());
        client.Input("<Cmd>file b<CR>");
        client.Input(TablineCommands.New());
        client.Input("<Cmd>file c<CR>");
        var three = await Until(t => t.Tabs.Select(x => x.Name).SequenceEqual(["[No Name]", "b", "c"]));
        Assert.Equal(["[No Name]", "b", "c"], three.Tabs.Select(x => x.Name));
        Assert.Equal(2, three.CurrentIndex);
        // nvim draws no tabline row of its own.
        string row0;
        lock (model) row0 = string.Concat(model.Grids[1].Rows[0].Select(c => c.Text));
        Assert.DoesNotContain("[No Name]", row0);

        // Drag c to the front; c stays current.
        var c = three.Tabs[2].Handle;
        client.Input(TablineCommands.Move(c, 2, 0)!);
        var moved = await Until(t => t.Tabs[0].Handle == c);
        Assert.Equal(["c", "[No Name]", "b"], moved.Tabs.Select(x => x.Name));
        Assert.Equal(c, moved.Current);

        // Select b, then close c from the background.
        var b = moved.Tabs[2].Handle;
        client.Input(TablineCommands.Select(b));
        await Until(t => t.Current == b);
        client.Input(TablineCommands.Close(c));
        var closed = await Until(t => t.Tabs.Count == 2);
        Assert.Equal(["[No Name]", "b"], closed.Tabs.Select(x => x.Name));
        Assert.Equal(b, closed.Current);

        client.Terminate();
    }
}
