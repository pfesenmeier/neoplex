using Neoplex.Core.Model;
using Neoplex.Core.MsgPack;
using Neoplex.Core.Nvim;

namespace Neoplex.Core.Tests;

/// <summary>Spawns the nvim on PATH. Skipped when there is none.</summary>
public class NvimIntegrationTests
{
    [Fact]
    public async Task AttachesDrawsAndTakesInput()
    {
        var nvim = NvimLocator.Find();
        Assert.SkipWhen(nvim is null, "no nvim on PATH");

        using var client = new NvimClient(new NvimClient.Options
        {
            Executable = nvim,
            Columns = 40,
            Rows = 10,
            ExtraArguments = ["--clean", "-n"],
            AllowOlderNvim = true,
        });
        var model = new UiModel();
        var flushed = new SemaphoreSlim(0);
        var closed = new TaskCompletionSource<Disconnect>();
        client.Redraw += batch =>
        {
            model.Apply(batch);
            flushed.Release();
        };
        client.Closed += code => closed.TrySetResult(code);

        await client.StartAsync();
        Assert.True(await flushed.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken), "no flush after attaching");
        Assert.Equal(40, model.Grids[1].Width);

        client.Input("ihello <lt>world><Esc>");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        string Row0() => string.Concat(model.Grids[1].Rows[0].Select(c => c.Text)).TrimEnd();
        while (Row0() != "hello <world>" && DateTime.UtcNow < deadline) await flushed.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal("hello <world>", Row0());

        client.TryResize(50, 12);
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (model.Grids[1].Width != 50 && DateTime.UtcNow < deadline) await flushed.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal((50, 12), (model.Grids[1].Width, model.Grids[1].Height));

        client.Command("qa!");
        var finished = await Task.WhenAny(closed.Task, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(closed.Task, finished);
        Assert.Equal(new Disconnect.Exited(0), await closed.Task);
    }

    /// <summary>Dropped files are edited with :drop, even with awkward names.</summary>
    [Fact]
    public async Task OpenEditsTheFiles()
    {
        var nvim = NvimLocator.Find();
        Assert.SkipWhen(nvim is null, "no nvim on PATH");

        var dir = Path.Combine(Path.GetTempPath(), "neoplex-open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var first = Path.Combine(dir, "a b%#.txt");
            var second = Path.Combine(dir, "second.txt");
            File.WriteAllText(first, "one");
            File.WriteAllText(second, "two");

            using var client = new NvimClient(new NvimClient.Options
            {
                Executable = nvim,
                ExtraArguments = ["--clean", "-n"],
                AllowOlderNvim = true,
            });
            await client.StartAsync();
            client.Open([first, second]);
            // Requests are answered in order, so this runs after the open.
            var names = await client.Rpc.RequestAsync("nvim_exec_lua",
                "return vim.tbl_map(function(b) return vim.api.nvim_buf_get_name(b) end, vim.tbl_filter(function(b) return vim.bo[b].buflisted and vim.api.nvim_buf_get_name(b) ~= '' end, vim.api.nvim_list_bufs()))",
                MsgPackValue.EmptyArray);
            var opened = names.ArrayValue!.Select(v => Path.GetFullPath(v.StringValue!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Equal(new HashSet<string>([first, second], StringComparer.OrdinalIgnoreCase), opened);
            var current = await client.Rpc.RequestAsync("nvim_exec_lua", "return vim.fn.getline(1)", MsgPackValue.EmptyArray);
            Assert.Equal("two", current.StringValue);
            client.Terminate();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
