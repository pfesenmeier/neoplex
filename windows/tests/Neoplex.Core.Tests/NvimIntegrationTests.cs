using Neoplex.Core.Model;
using Neoplex.Core.Nvim;

namespace Neoplex.Core.Tests;

/// <summary>Spawns the nvim on PATH. Skipped (passes trivially) when there is none.</summary>
public class NvimIntegrationTests
{
    [Fact]
    public async Task AttachesDrawsAndTakesInput()
    {
        if (NvimLocator.Find() is not string nvim) return;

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
        var closed = new TaskCompletionSource<int?>();
        client.Redraw += batch =>
        {
            model.Apply(batch);
            flushed.Release();
        };
        client.Closed += code => closed.TrySetResult(code);

        await client.StartAsync();
        Assert.True(await flushed.WaitAsync(TimeSpan.FromSeconds(10)), "no flush after attaching");
        Assert.Equal(40, model.Grids[1].Width);

        client.Input("ihello <lt>world><Esc>");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        string Row0() => string.Concat(model.Grids[1].Rows[0].Select(c => c.Text)).TrimEnd();
        while (Row0() != "hello <world>" && DateTime.UtcNow < deadline) await flushed.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal("hello <world>", Row0());

        client.TryResize(50, 12);
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (model.Grids[1].Width != 50 && DateTime.UtcNow < deadline) await flushed.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal((50, 12), (model.Grids[1].Width, model.Grids[1].Height));

        client.Command("qa!");
        var finished = await Task.WhenAny(closed.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(closed.Task, finished);
        Assert.Equal(0, await closed.Task);
    }
}
