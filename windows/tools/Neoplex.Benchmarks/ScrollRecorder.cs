using Neoplex.Core.Nvim;

namespace Neoplex.Benchmarks;

/// <summary>
/// Makes the benchmark input: a headless session that scrolls a large Lua file
/// with treesitter highlighting and resizes a few times, recorded like --record does.
/// </summary>
internal static class ScrollRecorder
{
    public static async Task<int> RunAsync(string outputPath)
    {
        if (NvimLocator.Find() is not string nvim)
        {
            Console.Error.WriteLine("no nvim on PATH");
            return 1;
        }
        var file = await LargeLuaFileAsync(nvim);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);

        using var client = new NvimClient(new NvimClient.Options
        {
            Spec = new ServerSpec(HostId.Windows, "", nvim),
            Files = [file],
            Columns = 200,
            Rows = 60,
            ExtraArguments = ["--clean", "-n", "-R"],
            RecordPath = outputPath,
        });
        var flushed = new SemaphoreSlim(0);
        var closed = new TaskCompletionSource();
        client.Redraw += _ => flushed.Release();
        client.Closed += _ => closed.TrySetResult();

        await client.StartAsync();
        await Settle(flushed);

        client.Command("set number cursorline");
        client.Command("lua vim.treesitter.start()");
        await Settle(flushed);

        async Task Keys(string keys, int times)
        {
            for (int i = 0; i < times; i++)
            {
                client.Input(keys);
                await Settle(flushed);
            }
        }

        foreach (var (cols, rows) in new[] { (200, 60), (160, 45), (240, 70), (120, 40) })
        {
            client.TryResize(cols, rows);
            await Settle(flushed);
            await Keys("<C-d>", 60);
            await Keys("<C-u>", 30);
            await Keys("<C-e>", 40);
        }

        client.Command("qa!");
        await Task.WhenAny(closed.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Console.WriteLine($"recorded {new FileInfo(outputPath).Length / 1024} KB to {outputPath} (scrolling {file})");
        return 0;
    }

    /// <summary>Waits for the first flush, then until nvim has been quiet for a moment.</summary>
    private static async Task Settle(SemaphoreSlim flushed)
    {
        await flushed.WaitAsync(TimeSpan.FromSeconds(5));
        while (await flushed.WaitAsync(TimeSpan.FromMilliseconds(30))) { }
    }

    /// <summary>runtime/lua/vim/_meta/options.gen.lua: about 9000 lines, shipped with every nvim.</summary>
    private static async Task<string> LargeLuaFileAsync(string nvim)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(nvim, ["--clean", "--headless", "-c", "lua io.stdout:write(vim.env.VIMRUNTIME)", "-c", "qa!"])
        {
            RedirectStandardOutput = true,
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var runtime = (await p.StandardOutput.ReadToEndAsync()).Trim();
        await p.WaitForExitAsync();
        var file = Path.Combine(runtime, "lua", "vim", "_meta", "options.gen.lua");
        if (!File.Exists(file)) throw new FileNotFoundException("no large Lua file in nvim's runtime", file);
        return file;
    }
}
