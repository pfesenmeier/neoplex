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

    /// <summary>
    /// identity.lua reads a git main checkout and worktree, and a jj repo and
    /// second workspace when jj is on PATH; a :cd sends the new identity.
    /// </summary>
    [Fact]
    public async Task ReportsTheRepoAndWorktree()
    {
        var nvim = NvimLocator.Find();
        Assert.SkipWhen(nvim is null, "no nvim on PATH");
        Assert.SkipWhen(Which("git") is null, "no git on PATH");

        var dir = Directory.CreateTempSubdirectory("neoplex-identity-");
        try
        {
            var main = Path.Combine(dir.FullName, "proj");
            Directory.CreateDirectory(main);
            Run("git", main, "init", "-q", "-b", "trunk");
            Run("git", main, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "--allow-empty", "-m", "x");
            Run("git", main, "worktree", "add", "-q", "-b", "feat", Path.Combine(dir.FullName, "proj.feat"));
            Directory.CreateDirectory(Path.Combine(main, "sub"));

            var checkout = await IdentityAt(nvim!, Path.Combine(main, "sub"));
            Assert.Equal(("git", "proj", null, "trunk"), (checkout.Vcs, checkout.Repo, checkout.Worktree, checkout.Ref));
            Assert.True(ServerIdentity.SamePath(main, checkout.Root!), checkout.Root);
            Assert.Equal("proj", checkout.Name);

            var worktree = await IdentityAt(nvim!, Path.Combine(dir.FullName, "proj.feat"));
            Assert.Equal(("git", "proj", "proj.feat", "feat"), (worktree.Vcs, worktree.Repo, worktree.Worktree, worktree.Ref));

            var outside = await IdentityAt(nvim!, dir.FullName);
            Assert.Null(outside.Root);
            Assert.Equal(dir.Name, outside.Name);

            if (Which("jj") is not null)
            {
                var jjMain = Path.Combine(dir.FullName, "jjr");
                Directory.CreateDirectory(jjMain);
                Run("jj", jjMain, "git", "init");
                Run("jj", jjMain, "workspace", "add", Path.Combine(dir.FullName, "jjr.ws"));
                var jj = await IdentityAt(nvim!, jjMain);
                Assert.Equal(("jj", "jjr", null), (jj.Vcs, jj.Repo, jj.Worktree));
                var workspace = await IdentityAt(nvim!, Path.Combine(dir.FullName, "jjr.ws"));
                Assert.Equal(("jj", "jjr", "jjr.ws"), (workspace.Vcs, workspace.Repo, workspace.Worktree));
            }

            // A :cd sends the new identity.
            using var client = new NvimClient(new NvimClient.Options
            {
                Executable = nvim,
                ExtraArguments = ["--clean", "-n"],
                AllowOlderNvim = true,
                WorkingDirectory = dir.FullName,
            });
            var changed = new TaskCompletionSource<ServerIdentity>();
            client.IdentityChanged += i => changed.TrySetResult(i);
            await client.StartAsync();
            Assert.Null(client.Identity!.Repo);
            client.Command("cd " + Path.Combine(dir.FullName, "proj.feat").Replace('\\', '/'));
            var moved = await changed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal("proj · proj.feat", moved.Name);
            Assert.Same(moved, client.Identity);
            client.Terminate();
        }
        finally
        {
            try { dir.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The tab menu's commands run through the server (Lua/run.lua): list a
    /// repo's worktrees, add one next to the main checkout, and the new one's
    /// identity points back at the main checkout. jj too when it is on PATH.
    /// </summary>
    [Fact]
    public async Task ListsAndAddsWorktreesThroughTheServer()
    {
        var nvim = NvimLocator.Find();
        Assert.SkipWhen(nvim is null, "no nvim on PATH");
        Assert.SkipWhen(Which("git") is null, "no git on PATH");
        var cancel = TestContext.Current.CancellationToken;

        var dir = Directory.CreateTempSubdirectory("neoplex-worktree-");
        try
        {
            var main = Path.Combine(dir.FullName, "proj");
            Directory.CreateDirectory(main);
            Run("git", main, "init", "-q", "-b", "trunk");
            Run("git", main, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "--allow-empty", "-m", "x");

            using (var client = await StartIn(nvim!, main))
            {
                var identity = client.Identity!;
                Assert.True(ServerIdentity.SamePath(main, identity.Main!), identity.Main);

                var path = Worktrees.DefaultPath(identity, "feat/a");
                Assert.True(ServerIdentity.SamePath(Path.Combine(dir.FullName, "proj.feat-a"), path), path);
                var added = await client.RunAsync(Worktrees.AddCommand("git", "feat/a", path, "HEAD", branchExists: false), identity.Root!, cancel);
                Assert.True(added.Succeeded, added.Error);

                var listed = await client.RunAsync(Worktrees.ListCommand("git"), identity.Root!, cancel);
                Assert.True(listed.Succeeded, listed.Error);
                var trees = Worktrees.Parse("git", listed.Stdout);
                Assert.Equal([("proj", "trunk", true), ("proj.feat-a", "feat/a", false)], trees.Select(t => (t.Name, t.Ref, t.IsMain)));

                // The same branch again fails with git's own message.
                var again = await client.RunAsync(Worktrees.AddCommand("git", "feat/a", path + "2", "HEAD", branchExists: true), identity.Root!, cancel);
                Assert.False(again.Succeeded);
                Assert.Contains("feat/a", again.Error);

                var missing = await client.RunAsync(["no-such-tool-neoplex"], identity.Root!, cancel);
                Assert.Equal(-1, missing.Code);
                client.Terminate();
            }
            using (var client = await StartIn(nvim!, Path.Combine(dir.FullName, "proj.feat-a")))
            {
                Assert.True(ServerIdentity.SamePath(main, client.Identity!.Main!), client.Identity.Main);
                client.Terminate();
            }

            if (Which("jj") is not null)
            {
                var jjMain = Path.Combine(dir.FullName, "jjr");
                Directory.CreateDirectory(jjMain);
                Run("jj", jjMain, "git", "init");
                using var client = await StartIn(nvim!, jjMain);
                var identity = client.Identity!;
                var path = Worktrees.DefaultPath(identity, "ws");
                var added = await client.RunAsync(Worktrees.AddCommand("jj", "ws", path, "@", branchExists: false), identity.Root!, cancel);
                Assert.True(added.Succeeded, added.Error);
                var listed = await client.RunAsync(Worktrees.ListCommand("jj"), identity.Root!, cancel);
                Assert.True(listed.Succeeded, listed.Error);
                var spaces = Worktrees.Parse("jj", listed.Stdout);
                Assert.Equal(["default", "ws"], spaces.Select(s => s.Name).Order());
                Assert.True(ServerIdentity.SamePath(path, spaces.Single(s => s.Name == "ws").Path), spaces.Single(s => s.Name == "ws").Path);
                client.Terminate();
            }
        }
        finally
        {
            try { dir.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<NvimClient> StartIn(string nvim, string folder)
    {
        var client = new NvimClient(new NvimClient.Options
        {
            Executable = nvim,
            ExtraArguments = ["--clean", "-n"],
            AllowOlderNvim = true,
            WorkingDirectory = folder,
        });
        await client.StartAsync();
        return client;
    }

    private static async Task<ServerIdentity> IdentityAt(string nvim, string folder)
    {
        using var client = new NvimClient(new NvimClient.Options
        {
            Executable = nvim,
            ExtraArguments = ["--clean", "-n"],
            AllowOlderNvim = true,
            WorkingDirectory = folder,
        });
        await client.StartAsync();
        var identity = client.Identity;
        client.Terminate();
        return identity ?? throw new InvalidOperationException("no identity at " + folder);
    }

    private static string? Which(string tool) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .SelectMany(d => new[] { Path.Combine(d, tool + ".exe"), Path.Combine(d, tool) })
            .FirstOrDefault(File.Exists);

    private static void Run(string tool, string folder, params string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo(tool)
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process = System.Diagnostics.Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"{tool} {string.Join(' ', args)}: {errors.Result}");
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
