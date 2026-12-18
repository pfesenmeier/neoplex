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
        Assert.Equal(expected, Tabline.ShortName(name));

    [Fact]
    public void SameBuffersComparesItemByItem()
    {
        Tabline With(long current, params string[] names) =>
            new(Tab(1), [], Buf(current), names.Select((n, i) => new TablineBuffer(Buf(i + 1), n)).ToList());
        Assert.True(With(1, "a", "b").SameBuffers(With(1, "a", "b")));
        Assert.False(With(1, "a", "b").SameBuffers(With(2, "a", "b")));
        Assert.False(With(1, "a", "b").SameBuffers(With(1, "a", "c")));
        Assert.True(Tabline.Empty.SameBuffers(new Tabline(default, [], null, [])));
    }

    /// <summary>With ext_tabline, nvim sends its listed buffers, and the buffer tabs' commands open, select and close them.</summary>
    [Fact]
    public async Task TheBufferTabsCommandsDriveNvimsBuffers()
    {
        var nvim = NvimLocator.Find();
        Assert.SkipWhen(nvim is null, "no nvim on PATH");
        var cancel = TestContext.Current.CancellationToken;

        using var client = new NvimClient(new NvimClient.Options
        {
            Spec = new(HostId.Windows, "", nvim),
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

        static IEnumerable<string> Names(Tabline t) => (t.Buffers ?? []).Select(b => b.Name);

        client.Input("<Cmd>file a<CR>");
        client.Input(BufferCommands.New());
        client.Input("<Cmd>file b<CR>");
        client.Input(BufferCommands.New());
        client.Input("<Cmd>file c<CR>");
        var three = await Until(t => Names(t).Select(Tabline.ShortName).SequenceEqual(["a", "b", "c"]));
        Assert.Equal(["a", "b", "c"], Names(three).Select(Tabline.ShortName));
        Assert.Equal(three.Buffers![2].Handle, three.CurrentBuffer);
        // nvim draws no tabline row of its own.
        string row0;
        lock (model) row0 = string.Concat(model.Grids[1].Rows[0].Select(c => c.Text));
        Assert.DoesNotContain(" b ", row0);

        // Show a, then close c from the background.
        var a = three.Buffers[0].Handle;
        client.Input(BufferCommands.Select(a));
        await Until(t => t.CurrentBuffer == a);
        client.Input(BufferCommands.Close(three.Buffers[2].Handle));
        var closed = await Until(t => (t.Buffers ?? []).Count == 2);
        Assert.Equal(["a", "b"], Names(closed).Select(Tabline.ShortName));
        Assert.Equal(a, closed.CurrentBuffer);

        client.Terminate();
    }
}
