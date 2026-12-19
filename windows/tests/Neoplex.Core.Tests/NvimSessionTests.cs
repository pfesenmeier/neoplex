using System.Collections.Concurrent;
using System.Diagnostics;
using Neoplex.Core.Model;
using Neoplex.Core.MsgPack;
using Neoplex.Core.Nvim;

namespace Neoplex.Core.Tests;

/// <summary>
/// :restart, :connect and :detach against a real nvim.exe. Skipped when there
/// is no nvim on PATH.
/// </summary>
public class NvimSessionTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    /// <summary>Collects a session's events and keeps a model as the app does.</summary>
    internal sealed class Harness : IDisposable
    {
        public readonly NvimSession Session;
        public UiModel Model = new();
        public readonly BlockingCollection<NvimSession.Event> Events = new();
        public int Fresh;

        public Harness(string? server = null, int columns = 60, int rows = 15, IReadOnlyList<string>? extra = null, HostId? host = null, IReadOnlyList<string>? files = null)
        {
            host ??= HostId.Windows;
            Session = new NvimSession(new NvimClient.Options
            {
                Spec = new(host, "", host.IsWindows ? NvimLocator.Find() : null),
                Files = files ?? [],
                Server = server,
                Columns = columns,
                Rows = rows,
                ExtraArguments = extra ?? ["--clean", "-n"],
                AllowOlderNvim = true,
            }, e =>
            {
                if (e is NvimSession.Event.Redraw r)
                {
                    if (r.Fresh)
                    {
                        Model = new UiModel();
                        Fresh++;
                    }
                    Model.Apply(r.Batch);
                }
                Events.Add(e);
            });
        }

        /// <summary>Waits for the first event of type T, skipping redraws and anything else before it.</summary>
        public T Next<T>() where T : NvimSession.Event
        {
            var deadline = DateTime.UtcNow + Wait;
            while (DateTime.UtcNow < deadline)
            {
                if (!Events.TryTake(out var e, TimeSpan.FromMilliseconds(200))) continue;
                if (e is T t) return t;
                if (e is NvimSession.Event.Ended or NvimSession.Event.AttachFailed && typeof(T) != e.GetType())
                    Assert.Fail($"waiting for {typeof(T).Name}, got {e}");
            }
            Assert.Fail($"no {typeof(T).Name} within {Wait}");
            return null!;
        }

        public async Task<MsgPackValue> Lua(string code) =>
            await Session.Current!.Rpc.RequestAsync("nvim_exec_lua", code, MsgPackValue.EmptyArray).WaitAsync(Wait);

        /// <summary>Waits until a flush leaves the model the way <paramref name="ok"/> wants.</summary>
        public void WaitForModel(Func<UiModel, bool> ok, string what)
        {
            var deadline = DateTime.UtcNow + Wait;
            while (DateTime.UtcNow < deadline)
            {
                if (ok(Model)) return;
                Events.TryTake(out var e, TimeSpan.FromMilliseconds(100));
                if (e is NvimSession.Event.Ended or NvimSession.Event.AttachFailed) Assert.Fail($"waiting for {what}, got {e}");
            }
            Assert.Fail($"timed out waiting for {what} (fresh {Fresh}, grid {(Model.Grids.TryGetValue(1, out var g) ? $"{g.Width}x{g.Height}" : "none")}, current {Session.Current?.Address})");
        }

        public void Dispose() => Session.Dispose();
    }

    internal static void SkipWithoutNvim() => Assert.SkipWhen(NvimLocator.Find() is null, "no nvim on PATH");

    private static int Pid(MsgPackValue v) => v.IntValue ?? throw new InvalidOperationException("no pid");

    [Fact]
    public async Task RestartMovesToTheNewServerAndKeepsTheSize()
    {
        SkipWithoutNvim();
        using var h = new Harness();
        await h.Session.StartAsync();
        h.WaitForModel(m => m.Grids.ContainsKey(1), "the first frame");
        int firstPid = Pid(await h.Lua("return vim.fn.getpid()"));
        h.Session.TryResize(70, 18);
        h.WaitForModel(m => m.Grids[1].Width == 70, "the resize");

        for (int i = 0; i < 3; i++)
        {
            h.Session.Current!.Input("<Cmd>restart<CR>");
            var moving = h.Next<NvimSession.Event.Moving>();
            Assert.IsType<NvimSession.Move.Restart>(moving.Move);
            var attached = h.Next<NvimSession.Event.Attached>();
            Assert.False(string.IsNullOrEmpty(attached.Address));
            int fresh = i + 1;
            h.WaitForModel(m => h.Fresh == fresh && m.Grids.TryGetValue(1, out var g) && g.Width == 70 && g.Height == 18, "the new server's frame at the old size");
        }
        int pid = Pid(await h.Lua("return vim.fn.getpid()"));
        Assert.NotEqual(firstPid, pid);
        Assert.False(NvimClient.IsAlive(firstPid), "the first nvim exited");
        // A restarted server is still ours, so closing the window quits it.
        Assert.True(h.Session.OwnsServer);

        h.Session.Current!.Input("<Cmd>qa!<CR>");
        var ended = h.Next<NvimSession.Event.Ended>();
        Assert.Equal(new Disconnect.Exited(0), ended.Disconnect);
    }

    [Fact]
    public async Task ConnectDetachAndCrash()
    {
        SkipWithoutNvim();
        var nvim = NvimLocator.Find()!;
        var pipe = OperatingSystem.IsWindows()
            ? $"//./pipe/neoplex-test-{Guid.NewGuid():N}"
            : Path.Combine(Path.GetTempPath(), $"neoplex-test-{Guid.NewGuid():N}.sock");
        using var server = Process.Start(new ProcessStartInfo(nvim)
        {
            ArgumentList = { "--clean", "-n", "--headless", "--listen", pipe },
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        try
        {
            using var h = new Harness();
            await h.Session.StartAsync();
            h.WaitForModel(m => m.Grids.ContainsKey(1), "the first frame");

            // The menu path: :connect typed into the current server.
            h.Session.Connect(pipe);
            var moving = h.Next<NvimSession.Event.Moving>();
            Assert.Equal(new NvimSession.Move.Connect(pipe), moving.Move);
            var attached = h.Next<NvimSession.Event.Attached>();
            Assert.Equal(pipe, attached.Address);
            Assert.Equal(server.Id, Pid(await h.Lua("return vim.fn.getpid()")));
            Assert.False(h.Session.OwnsServer);

            // :detach leaves the server running.
            h.Session.Detach();
            var ended = h.Next<NvimSession.Event.Ended>();
            Assert.IsType<Disconnect.Detached>(ended.Disconnect);
            Assert.False(server.HasExited);

            // --server: attach straight to it, then lose it.
            using var again = new Harness(server: pipe);
            await again.Session.StartAsync();
            again.WaitForModel(m => m.Grids.ContainsKey(1), "the frame from --server");
            server.Kill();
            var lost = again.Next<NvimSession.Event.Ended>();
            Assert.IsType<Disconnect.Lost>(lost.Disconnect);
        }
        finally
        {
            if (!server.HasExited) server.Kill();
        }
    }

    [Fact]
    public async Task ConnectToNothingFailsAndOffersTheOldServer()
    {
        SkipWithoutNvim();
        var old = NvimSession.ConnectRetry;
        using var h = new Harness();
        await h.Session.StartAsync();
        h.WaitForModel(m => m.Grids.ContainsKey(1), "the first frame");
        var address = h.Session.Current!.Address!;
        // nvim.exe checks the address before it lets go of the UI, so a typed :connect to
        // nothing just shows an error there. A connect event to nothing can still happen
        // (the server dies in between); with no server attached Connect attaches directly.
        h.Session.Detach();
        h.Next<NvimSession.Event.Ended>();
        NvimSession.ConnectRetry = TimeSpan.FromMilliseconds(300);
        try
        {
            h.Session.Connect("//./pipe/neoplex-nobody-" + Guid.NewGuid().ToString("N"));
            var failed = h.Next<NvimSession.Event.AttachFailed>();
            Assert.Equal(address, failed.Previous);
            h.Session.Connect(failed.Previous!);
            h.Next<NvimSession.Event.Attached>();
            h.Session.Current!.Input("<Cmd>qa!<CR>");
            h.Next<NvimSession.Event.Ended>();
        }
        finally
        {
            NvimSession.ConnectRetry = old;
        }
    }

    [Fact]
    public async Task DiscoveryListsTheCurrentServerFirst()
    {
        SkipWithoutNvim();
        using var h = new Harness();
        await h.Session.StartAsync();
        var address = h.Session.Current!.Address!;
        var listed = await ServerDiscovery.ListAsync(h.Session.Current, TestContext.Current.CancellationToken);
        Assert.Equal(address, listed[0].Address);
        Assert.True(listed[0].IsCurrent);

        // The pipe scan only finds servers on Windows.
        var scanned = await ServerDiscovery.ScanAsync();
        if (OperatingSystem.IsWindows()) Assert.Contains(scanned, s => s.Address.Equals(address, StringComparison.OrdinalIgnoreCase));
        h.Session.Current!.Input("<Cmd>qa!<CR>");
        h.Next<NvimSession.Event.Ended>();
    }
}

public class ServerDiscoveryTests
{
    [Fact]
    public void ParsesServerListOncePerPidCurrentFirst()
    {
        static MsgPackValue Server(string addr, int pid, long active, bool own) =>
            MsgPackValue.Map(("addr", addr), ("pid", pid), ("active", active), ("own", own));
        var list = MsgPackValue.Array(
            Server("//./pipe/nvim.1.0", 1, 5, false),
            Server("//./pipe/nvim.2.0", 2, 9, false),
            Server("//./pipe/nvim.3.0", 3, 1, false),
            Server("//./pipe/extra", 3, 1, true));
        var servers = ServerDiscovery.Parse(list, MsgPackValue.Array("box"));
        Assert.Equal(["//./pipe/nvim.3.0", "//./pipe/nvim.2.0", "//./pipe/nvim.1.0", "ssh://box"], servers.Select(s => s.Address));
        Assert.True(servers[0].IsCurrent);
        Assert.Equal("nvim.3.0", servers[0].Name);
    }

    [Fact]
    public void MergesScannedPipesNvimDidNotList()
    {
        // nvim.exe lists only itself; the pipe scan finds a detached server.
        List<KnownServer> listed = [new("//./pipe/nvim.3.0", 3, 1, IsCurrent: true), new("ssh://box")];
        List<KnownServer> scanned = [new("//./pipe/nvim.3.0", 3, 1), new("//./pipe/nvim.7.0", 7, 9)];
        var servers = ServerDiscovery.Merge(listed, scanned);
        Assert.Equal(["//./pipe/nvim.3.0", "//./pipe/nvim.7.0", "ssh://box"], servers.Select(s => s.Address));
        Assert.True(servers[0].IsCurrent);
    }

    [Fact]
    public void ReadsSshHosts()
    {
        var config = "Host a b *.wild !neg\r\n  HostName x\nhost=c # comment\nMatch all\nHost a d\n";
        Assert.Equal(["a", "b", "c", "d"], ServerDiscovery.SshHosts(config));
    }

    [Theory]
    [InlineData("//./pipe/nvim.42.0", typeof(NvimAddress.NamedPipe), "nvim.42.0")]
    [InlineData(@"\\.\pipe\nvim.42.0", typeof(NvimAddress.NamedPipe), "nvim.42.0")]
    [InlineData("127.0.0.1:6666", typeof(NvimAddress.Tcp), "127.0.0.1:6666")]
    [InlineData("[::1]:6666", typeof(NvimAddress.Tcp), "[::1]:6666")]
    [InlineData("/run/user/1000/nvim.1.0", typeof(NvimAddress.UnixSocket), "nvim.1.0")]
    [InlineData(@"C:\tmp\nvim.sock", typeof(NvimAddress.UnixSocket), "nvim.sock")]
    [InlineData("wsl://Ubuntu/run/user/1000/nvim.1.0", typeof(NvimAddress.Wsl), "nvim.1.0")]
    [InlineData("ssh://box", typeof(NvimAddress.Ssh), "ssh://box")]
    public void ParsesAddresses(string text, Type kind, string name)
    {
        var address = NvimAddress.Parse(text);
        Assert.IsType(kind, address);
        Assert.Equal(text, address.Text);
        Assert.Equal(name, address.Name);
    }

    [Fact]
    public void EscapesCommandArguments() =>
        Assert.Equal(@"a\ b\\c\|d\%e\#", NvimSession.EscapeCommandArgument(@"a b\c|d%e#"));
}
