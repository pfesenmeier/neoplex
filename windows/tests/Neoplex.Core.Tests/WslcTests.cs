using System.Diagnostics;
using Neoplex.Core.Nvim;

namespace Neoplex.Core.Tests;

/// <summary>The address and path rules for WSL containers, with no container needed.</summary>
public class WslcAddressTests
{
    [Fact]
    public void QualifiesUnixSocketsOfAServerInAContainer()
    {
        const string via = "wslc://neoplex-dev/tmp/run-dev/nvim.10.0";
        Assert.Equal("wslc://neoplex-dev/tmp/run-dev/nvim.12.0", NvimAddress.Qualify("/tmp/run-dev/nvim.12.0", via));
        // A loopback port stays as it is: Neoplex uses ports published under the same number.
        Assert.Equal("127.0.0.1:6666", NvimAddress.Qualify("127.0.0.1:6666", via));
        // A server on Windows keeps its addresses as they are.
        Assert.Equal("//./pipe/nvim.12.0", NvimAddress.Qualify("//./pipe/nvim.12.0", "//./pipe/nvim.10.0"));
        Assert.Equal("/tmp/x.sock", NvimAddress.Qualify("/tmp/x.sock", null));
    }

    [Fact]
    public void AServerOnEveryAddressIsReachedOnLoopback()
    {
        // How a server Neoplex started in a container names itself, in v:servername and :restart.
        Assert.Equal("127.0.0.1:7700", NvimAddress.Qualify("0.0.0.0:7700", "wslc://neoplex-dev/"));
        Assert.Equal("127.0.0.1:7700", NvimAddress.Qualify("0.0.0.0:7700", null));
        Assert.Equal("127.0.0.1:7700", NvimAddress.Qualify("[::]:7700", null));
    }

    [Fact]
    public void ReadsPortsPublishedUnderTheSameNumber()
    {
        const string inspect = """
            [{"Name": "/neoplex-dev", "Ports": {
              "7701/tcp": [{"HostIp": "127.0.0.1", "HostPort": "7701"}],
              "7700/tcp": [{"HostIp": "127.0.0.1", "HostPort": "7700"}],
              "7702/tcp": [{"HostIp": "127.0.0.1", "HostPort": "8702"}],
              "7703/udp": [{"HostIp": "127.0.0.1", "HostPort": "7703"}],
              "7704/tcp": [{"HostIp": "0.0.0.0", "HostPort": "7704"}],
              "7705/tcp": [{"HostIp": "192.168.1.5", "HostPort": "7705"}],
              "7706/tcp": null
            }}]
            """;
        // A different host number, UDP, an address other than loopback and an unpublished port are left out.
        Assert.Equal([7700, 7701, 7704], Wslc.ParsePublishedPorts(inspect));
        Assert.Empty(Wslc.ParsePublishedPorts("""[{"Name": "/neoplex-dev", "Ports": {}}]"""));
        Assert.Empty(Wslc.ParsePublishedPorts("not json"));
    }

    [Fact]
    public void ParsesWslcAddresses()
    {
        var a = Assert.IsType<NvimAddress.Wslc>(NvimAddress.Parse("wslc://neoplex-dev/tmp/nvim.sock"));
        Assert.Equal("neoplex-dev", a.Container);
        Assert.Equal("/tmp/nvim.sock", a.Path);
        Assert.Equal("/tmp/nvim.sock", a.Native);
        Assert.Equal("neoplex-dev: nvim.sock", a.Name);
        // The old WSL distro scheme is gone: it is just a path now.
        Assert.IsType<NvimAddress.UnixSocket>(NvimAddress.Parse("wsl://Ubuntu/tmp/nvim.sock"));
    }

    [Theory]
    [InlineData("/src/x.rs", "/src/x.rs")]
    [InlineData(@"src\x.rs", "src/x.rs")]
    [InlineData(@"C:\src\x.rs", null)]
    [InlineData("C:", null)]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\me", null)]
    [InlineData(@"\\server\share\x", null)]
    public void KeepsOnlyContainerPaths(string path, string? expected) =>
        Assert.Equal(expected, Wslc.ToContainerPath(path));

    [Fact]
    public void RelayArgumentsSurviveQuotes()
    {
        var args = WslcRelay.Arguments("/tmp/it's \"odd\".sock", TimeSpan.FromSeconds(2));
        var cmd = args[^1];
        Assert.StartsWith("lua loadstring(vim.base64.decode('", cmd);
        Assert.DoesNotContain("odd", cmd);
        Assert.EndsWith(", 2000)", cmd);
    }

    [Fact]
    public void ExecKeepsStdinOpenAndPutsTheDirectoryFirst()
    {
        Assert.SkipWhen(Wslc.Executable is null, "no wslc.exe");
        var start = Wslc.NvimStartInfo("box", ["--embed"], "/src");
        Assert.Equal(["exec", "-i", "-w", "/src", "box", "nvim", "--embed"], start.ArgumentList);
    }
}

/// <summary>
/// The container host against a real WSL container (docs/wslc.md). Uses
/// NEOPLEX_TEST_CONTAINER, or neoplex-dev. Skipped without wslc.exe, or when
/// the container can't be started or has no nvim.
/// </summary>
public class WslcTests
{
    private static readonly Lazy<Task<string?>> Target = new(FindTargetAsync);

    private static async Task<string?> FindTargetAsync()
    {
        if (Wslc.Executable is null) return null;
        var container = Environment.GetEnvironmentVariable("NEOPLEX_TEST_CONTAINER") is { Length: > 0 } wanted ? wanted : Wslc.DefaultContainer;
        try
        {
            await Wslc.EnsureRunningAsync(container);
        }
        catch (Wslc.WslcException) { return null; }
        return await RunAsync(container, "nvim", "--version") == 0 ? container : null;
    }

    private static async Task<string> RequireTargetAsync()
    {
        var target = await Target.Value;
        Assert.SkipWhen(target is null, "no WSL container with nvim");
        return target!;
    }

    /// <summary>Runs a command in the container and returns its exit code.</summary>
    private static async Task<int> RunAsync(string container, params string[] command)
    {
        var start = Wslc.ExecStartInfo(container, command);
        using var p = Process.Start(start)!;
        p.StandardInput.Close();
        await p.WaitForExitAsync();
        return p.ExitCode;
    }

    /// <summary>A headless nvim listening on a fresh socket in the container, run by a wslc.exe that lives as long as it does.</summary>
    private sealed class ContainerServer : IAsyncDisposable
    {
        public readonly string Container;
        private readonly string _id = Guid.NewGuid().ToString("N");
        public string Socket => $"/tmp/neoplex-test-{_id}.sock";
        private string PidFile => $"/tmp/neoplex-test-{_id}.pid";
        private readonly Process _wslc;

        private ContainerServer(string container)
        {
            Container = container;
            // The pid file lets the test kill it without pkill, which slim images lack.
            var start = Wslc.ExecStartInfo(container,
                ["sh", "-c", $"echo $$ > {PidFile}; exec nvim --clean --headless -n --listen {Socket}"]);
            _wslc = Process.Start(start)!;
        }

        /// <summary>Starts the server and waits until its socket exists.</summary>
        public static async Task<ContainerServer> StartAsync(string container)
        {
            var server = new ContainerServer(container);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                if (await RunAsync(container, "test", "-S", server.Socket) == 0) return server;
                await Task.Delay(100);
            }
            await server.DisposeAsync();
            throw new TimeoutException($"nvim in {container} did not listen on {server.Socket}");
        }

        public string Address => $"wslc://{Container}{Socket}";

        public Task KillAsync() => RunAsync(Container, "sh", "-c", $"kill -9 $(cat {PidFile}) 2>/dev/null; rm -f {PidFile}");

        public async ValueTask DisposeAsync()
        {
            await KillAsync();
            if (!_wslc.WaitForExit(2000)) _wslc.Kill(entireProcessTree: true);
            _wslc.Dispose();
        }
    }

    [Fact]
    public async Task AttachesThroughTheRelay()
    {
        var container = await RequireTargetAsync();
        await using var server = await ContainerServer.StartAsync(container);
        using var h = new NvimSessionTests.Harness(server: server.Address);
        await h.Session.StartAsync();
        h.WaitForModel(m => m.Grids.TryGetValue(1, out var g) && g.Width == 60, "the first frame");

        var name = await h.Lua("return vim.v.servername");
        Assert.Equal(server.Socket, name.StringValue);
        Assert.Equal("Linux", (await h.Lua("return vim.uv.os_uname().sysname")).StringValue);
        // Its pid is a Linux pid, not one to look up on Windows.
        Assert.False(h.Session.Current!.Info!.IsLocal);
        Assert.Equal(container, h.Session.Current!.Container);
    }

    [Fact]
    public async Task RestartComesBackThroughTheContainer()
    {
        var container = await RequireTargetAsync();
        await using var server = await ContainerServer.StartAsync(container);
        using var h = new NvimSessionTests.Harness(server: server.Address);
        await h.Session.StartAsync();
        h.WaitForModel(m => m.Grids.ContainsKey(1), "the first frame");
        int firstPid = (await h.Lua("return vim.fn.getpid()")).IntValue!.Value;

        h.Session.Current!.Input("<Cmd>restart<CR>");
        var moving = h.Next<NvimSession.Event.Moving>();
        // A server started with --listen comes back on the same socket, reached through the relay again.
        Assert.Equal(server.Address, moving.Move.Address);
        h.Next<NvimSession.Event.Attached>();
        h.WaitForModel(m => h.Fresh == 1 && m.Grids.ContainsKey(1), "the new server's frame");
        Assert.NotEqual(firstPid, (await h.Lua("return vim.fn.getpid()")).IntValue);

        h.Session.Current!.Input("<Cmd>qa!<CR>");
        Assert.Equal(new Disconnect.Exited(0), h.Next<NvimSession.Event.Ended>().Disconnect);
    }

    [Fact]
    public async Task DetachLeavesTheServerAndACrashIsLost()
    {
        var container = await RequireTargetAsync();
        await using var server = await ContainerServer.StartAsync(container);
        using (var h = new NvimSessionTests.Harness(server: server.Address))
        {
            await h.Session.StartAsync();
            h.WaitForModel(m => m.Grids.ContainsKey(1), "the first frame");
            h.Session.Detach();
            Assert.IsType<Disconnect.Detached>(h.Next<NvimSession.Event.Ended>().Disconnect);
        }

        using var again = new NvimSessionTests.Harness(server: server.Address);
        await again.Session.StartAsync();
        again.WaitForModel(m => m.Grids.ContainsKey(1), "the frame after reattaching");
        await server.KillAsync();
        Assert.IsType<Disconnect.Lost>(again.Next<NvimSession.Event.Ended>().Disconnect);
    }

    /// <summary>Whether the container publishes ports, so servers Neoplex starts there get a TCP address.</summary>
    private static async Task<bool> PublishesPortsAsync(string container) =>
        (await Wslc.PublishedPortsAsync(container)).Count > 0;

    private static async Task<string> RequireTcpTargetAsync()
    {
        var container = await RequireTargetAsync();
        Assert.SkipUnless(await PublishesPortsAsync(container), $"{container} publishes no ports (wslc run -p 127.0.0.1:7700-7709:7700-7709)");
        return container;
    }

    /// <summary>Lua that counts the server's Unix socket addresses.</summary>
    private const string UnixSockets = "return #vim.tbl_filter(function(a) return a:sub(1, 1) == '/' end, vim.fn.serverlist())";

    /// <summary>Checks the address of a server Neoplex started in the container: a loopback port if it publishes any, else its socket.</summary>
    private static async Task AssertContainerAddressAsync(string container, string address)
    {
        if (await PublishesPortsAsync(container))
        {
            var tcp = Assert.IsType<NvimAddress.Tcp>(NvimAddress.Parse(address));
            Assert.Equal("127.0.0.1", tcp.Host);
            Assert.Contains(tcp.Port, await Wslc.PublishedPortsAsync(container));
        }
        else
        {
            Assert.Equal(container, Assert.IsType<NvimAddress.Wslc>(NvimAddress.Parse(address)).Container);
        }
    }

    [Fact]
    public async Task StartsNvimInTheContainer()
    {
        var container = await RequireTargetAsync();
        var file = $"/tmp/neoplex-test-{Guid.NewGuid():N}.txt";
        Assert.Equal(0, await RunAsync(container, "sh", "-c", $"echo 'from the container' > {file}"));
        var windowsFile = Path.Combine(Path.GetTempPath(), "neoplex-not-seen.txt");
        try
        {
            using var h = new NvimSessionTests.Harness(container: container, files: [windowsFile, file]);
            await h.Session.StartAsync();
            h.WaitForModel(m => m.Grids.TryGetValue(1, out var g) && g.Width == 60, "the first frame");

            Assert.Equal("Linux", (await h.Lua("return vim.uv.os_uname().sysname")).StringValue);
            // Only the container path was opened; the Windows one was dropped.
            Assert.Equal(file, (await h.Lua("return vim.api.nvim_buf_get_name(0)")).StringValue);
            Assert.Equal("from the container", (await h.Lua("return vim.fn.getline(1)")).StringValue);
            Assert.Equal(1, (await h.Lua("return vim.fn.argc()")).IntValue);

            var client = h.Session.Current!;
            Assert.True(client.IsChild);
            Assert.False(client.Info!.IsLocal);
            await AssertContainerAddressAsync(container, client.Address!);
            // The default Unix socket too, for clients inside the container.
            Assert.Equal(1, (await h.Lua(UnixSockets)).IntValue);
            Assert.Equal(container, client.Container);
            Assert.True(h.Session.OwnsServer);

            client.Input("<Cmd>qa!<CR>");
            Assert.Equal(new Disconnect.Exited(0), h.Next<NvimSession.Event.Ended>().Disconnect);
        }
        finally
        {
            await RunAsync(container, "rm", "-f", file);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEmbeddedServerRestartsInTheContainer(bool tcp)
    {
        var container = await RequireTargetAsync();
        using var h = new NvimSessionTests.Harness(container: container, containerTcp: tcp);
        await h.Session.StartAsync();
        h.WaitForModel(m => m.Grids.ContainsKey(1), "the first frame");
        int firstPid = (await h.Lua("return vim.fn.getpid()")).IntValue!.Value;
        var first = h.Session.Current!.Address!;
        for (int i = 1; i <= 2; i++)
        {
            h.Session.Current!.Input("<Cmd>restart<CR>");
            var moving = h.Next<NvimSession.Event.Moving>();
            if (tcp)
            {
                await AssertContainerAddressAsync(container, moving.Move.Address);
                // --listen is in argv, so a TCP server comes back on the same port.
                if (NvimAddress.Parse(first) is NvimAddress.Tcp) Assert.Equal(first, moving.Move.Address);
            }
            else
            {
                // The new server's socket, qualified back to the container.
                Assert.Equal(container, Assert.IsType<NvimAddress.Wslc>(NvimAddress.Parse(moving.Move.Address)).Container);
            }
            h.Next<NvimSession.Event.Attached>();
            h.WaitForModel(m => h.Fresh == i && m.Grids.TryGetValue(1, out var g) && g.Width == 60, $"restart {i}'s frame");
            Assert.Equal(container, h.Session.Current!.Container);
            Assert.Equal(1, (await h.Lua(UnixSockets)).IntValue);
        }
        Assert.NotEqual(firstPid, (await h.Lua("return vim.fn.getpid()")).IntValue);
        // Started by :restart from a server this window started, so closing quits it.
        Assert.True(h.Session.OwnsServer);

        h.Session.Current!.Input("<Cmd>qa!<CR>");
        Assert.Equal(new Disconnect.Exited(0), h.Next<NvimSession.Event.Ended>().Disconnect);
    }

    [Fact]
    public async Task AnEmbeddedServerCanBeDetachedAndFoundAgain()
    {
        var container = await RequireTargetAsync();
        string address;
        using (var h = new NvimSessionTests.Harness(container: container))
        {
            await h.Session.StartAsync();
            h.WaitForModel(m => m.Grids.ContainsKey(1), "the first frame");
            address = h.Session.Current!.Address!;
            h.Session.Detach();
            Assert.IsType<Disconnect.Detached>(h.Next<NvimSession.Event.Ended>().Disconnect);
        }

        using var again = new NvimSessionTests.Harness(server: address);
        await again.Session.StartAsync();
        again.WaitForModel(m => m.Grids.ContainsKey(1), "the frame after reattaching");
        again.Session.Current!.Input("<Cmd>qa!<CR>");
        Assert.Equal(new Disconnect.Exited(0), again.Next<NvimSession.Event.Ended>().Disconnect);
    }

    [Fact]
    public async Task EachServerGetsItsOwnPort()
    {
        var container = await RequireTcpTargetAsync();
        using var a = new NvimSessionTests.Harness(container: container);
        await a.Session.StartAsync();
        a.WaitForModel(m => m.Grids.ContainsKey(1), "the first server's frame");
        using var b = new NvimSessionTests.Harness(container: container);
        await b.Session.StartAsync();
        b.WaitForModel(m => m.Grids.ContainsKey(1), "the second server's frame");
        Assert.IsType<NvimAddress.Tcp>(NvimAddress.Parse(a.Session.Current!.Address!));
        Assert.NotEqual(a.Session.Current!.Address, b.Session.Current!.Address);
        a.Session.Current!.Input("<Cmd>qa!<CR>");
        b.Session.Current!.Input("<Cmd>qa!<CR>");
        a.Next<NvimSession.Event.Ended>();
        b.Next<NvimSession.Event.Ended>();
    }

    [Fact]
    public async Task NvimExeConnectsToAContainerServer()
    {
        var container = await RequireTcpTargetAsync();
        NvimSessionTests.SkipWithoutNvim();
        // A server in the container, kept up by its own window.
        using var owner = new NvimSessionTests.Harness(container: container);
        await owner.Session.StartAsync();
        owner.WaitForModel(m => m.Grids.ContainsKey(1), "the container server's frame");
        var address = owner.Session.Current!.Address!;
        Assert.IsType<NvimAddress.Tcp>(NvimAddress.Parse(address));

        using var h = new NvimSessionTests.Harness();
        await h.Session.StartAsync();
        h.WaitForModel(m => m.Grids.ContainsKey(1), "nvim.exe's frame");
        // Plain :connect typed into nvim.exe, with an address it can reach itself.
        h.Session.Connect(address);
        Assert.Equal(new NvimSession.Move.Connect(address), h.Next<NvimSession.Event.Moving>().Move);
        Assert.Equal(address, h.Next<NvimSession.Event.Attached>().Address);
        Assert.Equal("Linux", (await h.Lua("return vim.uv.os_uname().sysname")).StringValue);
        Assert.False(h.Session.Current!.Info!.IsLocal);
        Assert.False(h.Session.OwnsServer);

        // Still answering after the channel closes: a detach, not a crash.
        h.Session.Detach();
        Assert.IsType<Disconnect.Detached>(h.Next<NvimSession.Event.Ended>().Disconnect);

        // Gone from the port (the forwarder still accepts, then drops): lost.
        using var again = new NvimSessionTests.Harness(server: address);
        await again.Session.StartAsync();
        again.WaitForModel(m => m.Grids.ContainsKey(1), "the frame over TCP");
        var pid = (await again.Lua("return vim.fn.getpid()")).IntValue!.Value;
        await RunAsync(container, "kill", "-KILL", pid.ToString());
        Assert.IsType<Disconnect.Lost>(again.Next<NvimSession.Event.Ended>().Disconnect);
    }

    [Fact]
    public async Task AMissingSocketSaysWhy()
    {
        var container = await RequireTargetAsync();
        var address = NvimAddress.Parse($"wslc://{container}/tmp/neoplex-test-missing.sock");
        var e = await Assert.ThrowsAsync<NvimTransport.ConnectException>(
            () => NvimTransport.ConnectAsync(address, TimeSpan.FromMilliseconds(200)));
        Assert.Contains("could not connect to /tmp/neoplex-test-missing.sock", e.Message);
    }

    [Fact]
    public async Task AMissingContainerSaysWhy()
    {
        Assert.SkipWhen(Wslc.Executable is null, "no wslc.exe");
        var address = NvimAddress.Parse($"wslc://neoplex-test-{Guid.NewGuid():N}/tmp/x.sock");
        var e = await Assert.ThrowsAsync<NvimTransport.ConnectException>(
            () => NvimTransport.ConnectAsync(address, TimeSpan.FromMilliseconds(200)));
        Assert.Contains("could not start container", e.Message);
    }

    [Fact]
    public async Task RelayPassesBytesBothWays()
    {
        var container = await RequireTargetAsync();
        await using var server = await ContainerServer.StartAsync(container);
        await using var stream = await NvimTransport.ConnectAsync(NvimAddress.Parse(server.Address), TimeSpan.FromSeconds(10));
        var rpc = new Rpc.RpcConnection(stream, stream, null);
        rpc.Start();
        var result = await rpc.RequestAsync("nvim_eval", "1 + 41").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(42, result.IntValue);
    }
}
