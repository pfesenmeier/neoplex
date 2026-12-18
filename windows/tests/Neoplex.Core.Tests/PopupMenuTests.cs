using Neoplex.Core.Model;
using Neoplex.Core.Nvim;
using Neoplex.Core.Redraw;
using V = Neoplex.Core.MsgPack.MsgPackValue;

namespace Neoplex.Core.Tests;

public class PopupMenuTests
{
    [Fact]
    public void DecodesPopupmenuShow()
    {
        var e = RedrawEvent.Decode("popupmenu_show", [
            V.Array(V.Array("alpha", "f", "[LS]", "doc"), V.Array("beta", "", "", "")),
            V.Int(-1), V.Int(3), V.Int(5), V.Int(1),
        ]);
        var menu = Assert.IsType<RedrawEvent.PopupmenuShow>(e).Menu;
        Assert.Equal([new PopupMenuItem("alpha", "f", "[LS]", "doc"), new PopupMenuItem("beta")], menu.Items);
        Assert.Equal((-1, 3, 5, 1), (menu.Selected, menu.Row, menu.Col, menu.Grid));
        Assert.Null(menu.SelectedItem);
    }

    [Fact]
    public void AShowWithoutItemsOrAnchorIsMalformed()
    {
        Assert.IsType<RedrawEvent.Malformed>(RedrawEvent.Decode("popupmenu_show", [V.EmptyArray, V.Int(0)]));
        Assert.IsType<RedrawEvent.Malformed>(RedrawEvent.Decode("popupmenu_show",
            [V.Array(V.Array(V.Int(1))), V.Int(0), V.Int(0), V.Int(0), V.Int(1)]));
    }

    [Fact]
    public void TheModelShowsSelectsAndHidesTheMenuOutsideTheTextSnapshot()
    {
        var m = new UiModel();
        m.Apply(new RedrawEvent.GridResize(1, 3, 1));
        var before = m.TextSnapshot();
        var menu = new PopupMenu([new PopupMenuItem("a"), new PopupMenuItem("b")], -1, 0, 0, 1);
        m.Apply(new RedrawEvent.PopupmenuShow(menu));
        m.Apply(new RedrawEvent.PopupmenuSelect(1));
        var shown = m.Snapshot().PopupMenu!;
        Assert.Equal("b", shown.SelectedItem?.Word);
        // Only the selection changed, so the app keeps its list.
        Assert.Same(menu.Items, shown.Items);
        Assert.Equal(before, m.TextSnapshot());
        m.Apply(RedrawEvent.PopupmenuHide.Instance);
        Assert.Null(m.PopupMenu);
        // A select with no menu shown does nothing.
        m.Apply(new RedrawEvent.PopupmenuSelect(0));
        Assert.Null(m.PopupMenu);
    }

    [Theory]
    // Room below: under the anchor row, at the anchor column.
    [InlineData(10, 20, 30, 50, 100, 10, 30, 50)]
    // Not enough room below and more above: above, cut to the room there.
    [InlineData(10, 80, 90, 50, 100, 10, 30, 50)]
    [InlineData(10, 30, 40, 50, 45, 10, 0, 30)]
    // Not enough room either way, more below: below, cut.
    [InlineData(10, 10, 20, 50, 60, 10, 20, 40)]
    // Too far right: moved left to stay in the area.
    [InlineData(90, 20, 30, 50, 100, 50, 30, 50)]
    public void PlaceKeepsTheMenuInTheArea(double x, double top, double bottom, double height, double areaHeight,
        double left, double expectedTop, double expectedHeight) =>
        Assert.Equal((left, expectedTop, expectedHeight), PopupMenu.Place(x, top, bottom, 50, height, 100, areaHeight));

    [Fact]
    public void AttachAsksForTheExternalPopupMenu()
    {
        var options = NvimClient.AttachOptions(new NvimClient.Options { ExtPopupmenu = true });
        Assert.Equal(true, options["ext_popupmenu"]?.BoolValue);
        Assert.Null(NvimClient.AttachOptions(new NvimClient.Options())["ext_popupmenu"]);
    }

    /// <summary>
    /// With ext_popupmenu, keyword completion and the wildmenu with wildoptions=pum
    /// arrive as popupmenu events, nvim draws neither into the grid, and picking an
    /// item through nvim_select_popupmenu_item inserts it.
    /// </summary>
    [Fact]
    public async Task CompletionAndTheWildmenuArriveAsPopupmenuEvents()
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
            ExtPopupmenu = true,
        });
        var model = new UiModel();
        var flushed = new SemaphoreSlim(0);
        client.Redraw += batch =>
        {
            lock (model) model.Apply(batch);
            flushed.Release();
        };
        await client.StartAsync();

        async Task<T> Until<T>(Func<UiModel, T> read, Func<T, bool> done)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                lock (model) { var value = read(model); if (done(value)) return value; }
                await flushed.WaitAsync(TimeSpan.FromSeconds(1), cancel);
            }
            lock (model) return read(model);
        }
        string Rows() { lock (model) return string.Join("\n", model.Grids[1].Rows.Select(r => string.Concat(r.Select(c => c.Text)))); }

        client.Input("iapple apricot avocado<CR>a<C-n>");
        var menu = await Until(m => m.PopupMenu, p => p is { Items.Count: 3 });
        Assert.NotNull(menu);
        Assert.Equal(["apple", "apricot", "avocado"], menu.Items.Select(i => i.Word));
        Assert.Equal(0, menu.Selected);
        Assert.Equal((1, 0, 1), (menu.Row, menu.Col, menu.Grid));
        // nvim doesn't draw the menu itself: the row under the anchor stays empty.
        Assert.DoesNotContain("apricot", Rows().Split('\n')[2]);

        client.Input("<C-n>");
        await Until(m => m.PopupMenu?.Selected, s => s == 1);
        client.SelectPopupMenuItem(2, insert: true, finish: true);
        await Until(m => m.PopupMenu, p => p is null);
        await Until(_ => Rows(), r => r.Split('\n')[1].StartsWith("avocado", StringComparison.Ordinal));
        Assert.StartsWith("avocado", Rows().Split('\n')[1]);

        // The wildmenu as a popup menu, anchored on the cmdline row.
        client.Input("<Esc><Cmd>set wildoptions=pum<CR>:set wildm<Tab>");
        var wild = await Until(m => m.PopupMenu, p => p is { Items.Count: > 1 });
        Assert.NotNull(wild);
        Assert.Contains("wildmenu", wild.Items.Select(i => i.Word));
        Assert.Equal(11, wild.Row);
        client.Input("<Esc>");
        Assert.Null(await Until(m => m.PopupMenu, p => p is null));

        client.Terminate();
    }
}
