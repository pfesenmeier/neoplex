using System.Diagnostics;
using Neoplex.Core.MsgPack;
using Neoplex.Core.Nvim;

namespace Neoplex.Core.Tests;

/// <summary>The address rules for WSL, with no WSL needed.</summary>
public class WslAddressTests
{
    [Fact]
    public void QualifiesUnixSocketsOfAServerInWsl()
    {
        const string via = "wsl://Ubuntu/run/user/1000/nvim.10.0";
        Assert.Equal("wsl://Ubuntu/run/user/1000/nvim.12.0", NvimAddress.Qualify("/run/user/1000/nvim.12.0", via));
        // WSL forwards localhost ports, so TCP stays bare.
        Assert.Equal("127.0.0.1:6666", NvimAddress.Qualify("127.0.0.1:6666", via));
        // A server on Windows keeps its addresses as they are.
        Assert.Equal("//./pipe/nvim.12.0", NvimAddress.Qualify("//./pipe/nvim.12.0", "//./pipe/nvim.10.0"));
        Assert.Equal("/tmp/x.sock", NvimAddress.Qualify("/tmp/x.sock", null));
    }

    [Fact]
    public void ParsesWslAddresses()
    {
        var a = Assert.IsType<NvimAddress.Wsl>(NvimAddress.Parse("wsl://Ubuntu-24.04/tmp/nvim.sock"));
        Assert.Equal("Ubuntu-24.04", a.Distro);
        Assert.Equal("/tmp/nvim.sock", a.Path);
        Assert.Equal("/tmp/nvim.sock", a.Native);
        Assert.Equal("Ubuntu-24.04: nvim.sock", a.Name);
    }

    [Fact]
    public void ReadsTheDistroList()
    {
        // As wsl.exe writes it once decoded: a BOM, CRLF line ends, a trailing blank line.
        Assert.Equal(["Ubuntu-24.04", "Debian"], Wsl.ParseDistroList("﻿Ubuntu-24.04\r\nDebian\r\n\r\n"));
        Assert.Empty(Wsl.ParseDistroList(""));
    }

    [Fact]
    public void ReadsTheNvimLookup()
    {
        Assert.Equal("/home/me/.local/bin/nvim", Wsl.ParseNvimLookup("Welcome!\n__NEOPLEX_NVIM__\n/home/me/.local/bin/nvim\n"));
        // Found nothing, or the shell never got as far as the marker.
        Assert.Null(Wsl.ParseNvimLookup("__NEOPLEX_NVIM__\n"));
        Assert.Null(Wsl.ParseNvimLookup("bash: oops\n"));
    }

    [Fact]
    public void KeepsWhatTheLoginShellChanged()
    {
        var output =
            "__NEOPLEX_BASE__\0PATH=/usr/bin\0HOME=/home/me\0WSL_INTEROP=/run/WSL/1_interop\0"
            + "Welcome to Ubuntu!\n__NEOPLEX_NVIM__\n/home/me/.local/bin/nvim\n__NEOPLEX_ENV__\n"
            + "PATH=/home/me/.local/bin:/usr/bin\0HOME=/home/me\0EDITOR=nvim\0WSL_INTEROP=/run/WSL/2_interop\0SHLVL=2\0MULTI=a\nb\0";
        var login = Wsl.ParseLogin(output)!;
        Assert.Equal("/home/me/.local/bin/nvim", login.Nvim);
        // Unchanged, per-session and multi-line variables stay out.
        Assert.Equal([("PATH", "/home/me/.local/bin:/usr/bin"), ("EDITOR", "nvim")], login.Environment);
        Assert.Null(Wsl.ParseLogin("__NEOPLEX_BASE__\0PATH=/usr/bin\0__NEOPLEX_NVIM__\n__NEOPLEX_ENV__\nPATH=/usr/bin\0"));
    }

    [Theory]
    [InlineData(@"C:\src\x.rs", "/mnt/c/src/x.rs")]
    [InlineData(@"d:\", "/mnt/d/")]
    [InlineData("C:", "/mnt/c/")]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\me\x.rs", "/home/me/x.rs")]
    [InlineData(@"\\wsl$\ubuntu\home\me", "/home/me")]
    [InlineData(@"\\wsl.localhost\Ubuntu", "/")]
    [InlineData(@"\\wsl.localhost\Debian\home\me", null)]
    [InlineData(@"\\server\share\x", null)]
    [InlineData("/etc/hosts", "/etc/hosts")]
    [InlineData(@"src\x.rs", "src/x.rs")]
    public void TranslatesWindowsPaths(string windows, string? linux) =>
        Assert.Equal(linux, Wsl.ToLinuxPath(windows, "Ubuntu"));

    [Fact]
    public void RelayArgumentsSurviveQuotes()
    {
        var args = WslRelay.Arguments("/tmp/it's \"odd\".sock", TimeSpan.FromSeconds(2));
        var cmd = args[^1];
        Assert.StartsWith("lua loadstring(vim.base64.decode('", cmd);
        Assert.DoesNotContain("odd", cmd);
        Assert.EndsWith(", 2000)", cmd);
    }
}

/// <summary>
/// The relay against an nvim in a real distro (docs/windows.md, W5). Uses
/// NEOPLEX_TEST_DISTRO, or the first distro with nvim on its login PATH.
/// Skipped without WSL or without nvim in a distro.
/// </summary>
public class WslRelayTests
{
    private static readonly Lazy<Task<(string Distro, string Nvim)?>> Target = new(FindTargetAsync);

    private static async Task<(string, string)?> FindTargetAsync()
    {
        if (Wsl.Executable is null) return null;
        var wanted = Environment.GetEnvironmentVariable("NEOPLEX_TEST_DISTRO");
        var distros = wanted is { Length: > 0 } ? [wanted] : await Wsl.ListDistrosAsync();
        foreach (var distro in distros)
        {
            try { return (distro, await Wsl.FindNvimAsync(distro)); }
            catch (Wsl.WslException) { }
        }
        return null;
    }

    private static async Task<(string Distro, string Nvim)> RequireTargetAsync()
    {
        var target = await Target.Value;
        Assert.SkipWhen(target is null, "no WSL distro with nvim");
        return target!.Value;
    }

    /// <summary>A headless nvim listening on a fresh socket in the distro, run by a wsl.exe that lives as long as it does.</summary>
    private sealed class DistroServer : IAsyncDisposable
    {
        public readonly string Distro;
        public readonly string Socket = $"/tmp/neoplex-test-{Guid.NewGuid():N}.sock";
        private readonly Process _wsl;

        private DistroServer(string distro, string nvim)
        {
            Distro = distro;
            var start = Wsl.DistroStartInfo(distro);
            foreach (var a in new[] { nvim, "--clean", "--headless", "-n", "--listen", Socket }) start.ArgumentList.Add(a);
            _wsl = Process.Start(start)!;
        }

        /// <summary>Starts the server and waits until its socket exists.</summary>
        public static async Task<DistroServer> StartAsync(string distro, string nvim)
        {
            var server = new DistroServer(distro, nvim);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                var start = Wsl.DistroStartInfo(distro);
                foreach (var a in new[] { "test", "-S", server.Socket }) start.ArgumentList.Add(a);
                using var p = Process.Start(start)!;
                await p.WaitForExitAsync();
                if (p.ExitCode == 0) return server;
                await Task.Delay(100);
            }
            await server.DisposeAsync();
            throw new TimeoutException($"nvim in {distro} did not listen on {server.Socket}");
        }

        public string Address => $"wsl://{Distro}{Socket}";

        public async Task KillAsync()
        {
            var start = Wsl.DistroStartInfo(Distro);
            foreach (var a in new[] { "pkill", "-KILL", "-f", Socket }) start.ArgumentList.Add(a);
            using var p = Process.Start(start)!;
            await p.WaitForExitAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await KillAsync();
            if (!_wsl.WaitForExit(2000)) _wsl.Kill(entireProcessTree: true);
            _wsl.Dispose();
        }
    }

    [Fact]
    public async Task AttachesThroughTheRelay()
    {
        var (distro, nvim) = await RequireTargetAsync();
        await using var server = await DistroServer.StartAsync(distro, nvim);
        using var h = new NvimSessionTests.Harness(server: server.Address);
        await h.Session.StartAsync();
        h.WaitForModel(m => m.Grids.TryGetValue(1, out var g) && g.Width == 60, "the first frame");

        var name = await h.Lua("return vim.v.servername");
        Assert.Equal(server.Socket, name.StringValue);
        Assert.Equal("Linux", (await h.Lua("return vim.uv.os_uname().sysname")).StringValue);
        // Its pid is a Linux pid, not one to look up on Windows.
        Assert.False(h.Session.Current!.Info!.IsLocal);
    }

    [Fact]
    public async Task RestartComesBackThroughTheDistro()
    {
        var (distro, nvim) = await RequireTargetAsync();
        await using var server = await DistroServer.StartAsync(distro, nvim);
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
        var (distro, nvim) = await RequireTargetAsync();
        await using var server = await DistroServer.StartAsync(distro, nvim);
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

    [Fact]
    public async Task StartsNvimInTheDistro()
    {
        var (distro, _) = await RequireTargetAsync();
        var file = Path.Combine(Path.GetTempPath(), $"neoplex-wsl-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, "from windows\n");
        try
        {
            using var h = new NvimSessionTests.Harness(distro: distro, files: [file]);
            await h.Session.StartAsync();
            h.WaitForModel(m => m.Grids.TryGetValue(1, out var g) && g.Width == 60, "the first frame");

            Assert.Equal("Linux", (await h.Lua("return vim.uv.os_uname().sysname")).StringValue);
            // The Windows file was opened by its /mnt path.
            Assert.Equal(Wsl.ToLinuxPath(file, distro), (await h.Lua("return vim.api.nvim_buf_get_name(0)")).StringValue);
            Assert.Equal("from windows", (await h.Lua("return vim.fn.getline(1)")).StringValue);
            // The login shell's PATH, so nvim's own children find what a terminal would.
            var login = await Wsl.LoginAsync(distro);
            if (login.Environment.FirstOrDefault(kv => kv.Key == "PATH") is { Value: { } path })
                Assert.Equal(path, (await h.Lua("return vim.env.PATH")).StringValue);

            var client = h.Session.Current!;
            Assert.True(client.IsChild);
            Assert.False(client.Info!.IsLocal);
            // A loopback port Windows reaches directly, plus the default Unix socket for clients in the distro.
            Assert.IsType<NvimAddress.Tcp>(NvimAddress.Parse(client.Address!));
            Assert.Equal(distro, client.Distro);
            Assert.Equal(1, (await h.Lua(UnixSockets)).IntValue);
            Assert.True(h.Session.OwnsServer);

            client.Input("<Cmd>qa!<CR>");
            Assert.Equal(new Disconnect.Exited(0), h.Next<NvimSession.Event.Ended>().Disconnect);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>Lua that counts the server's Unix socket addresses.</summary>
    private const string UnixSockets = "return #vim.tbl_filter(function(a) return a:sub(1, 1) == '/' end, vim.fn.serverlist())";

    [Fact]
    public async Task AnEmbeddedServerRestartsOnItsPort()
    {
        var (distro, _) = await RequireTargetAsync();
        using var h = new NvimSessionTests.Harness(distro: distro);
        await h.Session.StartAsync();
        h.WaitForModel(m => m.Grids.ContainsKey(1), "the first frame");
        int firstPid = (await h.Lua("return vim.fn.getpid()")).IntValue!.Value;
        for (int i = 1; i <= 2; i++)
        {
            h.Session.Current!.Input("<Cmd>restart<CR>");
            var moving = h.Next<NvimSession.Event.Moving>();
            // The new server gets a new free port (argv says port 0), reached straight from Windows.
            Assert.IsType<NvimAddress.Tcp>(NvimAddress.Parse(moving.Move.Address));
            h.Next<NvimSession.Event.Attached>();
            h.WaitForModel(m => h.Fresh == i && m.Grids.TryGetValue(1, out var g) && g.Width == 60, $"restart {i}'s frame");
            Assert.Equal(distro, h.Session.Current!.Distro);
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
        var (distro, _) = await RequireTargetAsync();
        string address;
        using (var h = new NvimSessionTests.Harness(distro: distro))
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
    public async Task NvimExeConnectsToADistroServer()
    {
        var (distro, _) = await RequireTargetAsync();
        NvimSessionTests.SkipWithoutNvim();
        // A server in the distro, kept up by its own window.
        using var owner = new NvimSessionTests.Harness(distro: distro);
        await owner.Session.StartAsync();
        owner.WaitForModel(m => m.Grids.ContainsKey(1), "the distro server's frame");
        var address = owner.Session.Current!.Address!;
        var forwarding = Stopwatch.StartNew();
        Assert.True(await owner.Session.Current!.WaitUntilReachableAsync(TimeSpan.FromSeconds(10)), $"{address} never reachable from Windows");
        TestContext.Current.SendDiagnosticMessage($"{address} reachable from Windows after {forwarding.ElapsedMilliseconds}ms");

        using var h = new NvimSessionTests.Harness();
        await h.Session.StartAsync();
        h.WaitForModel(m => m.Grids.ContainsKey(1), "nvim.exe's frame");
        // Plain :connect typed into nvim.exe, with an address it can reach itself.
        h.Session.Connect(address);
        Assert.Equal(new NvimSession.Move.Connect(address), h.Next<NvimSession.Event.Moving>().Move);
        Assert.Equal(address, h.Next<NvimSession.Event.Attached>().Address);
        Assert.Equal("Linux", (await h.Lua("return vim.uv.os_uname().sysname")).StringValue);
        Assert.Equal(distro, h.Session.Current!.Distro);
        Assert.False(h.Session.OwnsServer);

        // Still taking connections after the channel closes: a detach, not a crash.
        h.Session.Detach();
        Assert.IsType<Disconnect.Detached>(h.Next<NvimSession.Event.Ended>().Disconnect);

        // Gone from the port: lost.
        using var again = new NvimSessionTests.Harness(server: address);
        await again.Session.StartAsync();
        again.WaitForModel(m => m.Grids.ContainsKey(1), "the frame over TCP");
        var pid = (await again.Lua("return vim.fn.getpid()")).IntValue!.Value;
        var kill = Wsl.DistroStartInfo(distro);
        foreach (var a in new[] { "kill", "-KILL", pid.ToString() }) kill.ArgumentList.Add(a);
        using (var p = Process.Start(kill)!) await p.WaitForExitAsync();
        Assert.IsType<Disconnect.Lost>(again.Next<NvimSession.Event.Ended>().Disconnect);
    }

    [Fact]
    public async Task AMissingSocketSaysWhy()
    {
        var (distro, _) = await RequireTargetAsync();
        var address = NvimAddress.Parse($"wsl://{distro}/tmp/neoplex-test-missing.sock");
        var e = await Assert.ThrowsAsync<NvimTransport.ConnectException>(
            () => NvimTransport.ConnectAsync(address, TimeSpan.FromMilliseconds(200)));
        Assert.Contains("could not connect to /tmp/neoplex-test-missing.sock", e.Message);
    }

    [Fact]
    public async Task RelayPassesBytesBothWays()
    {
        var (distro, nvim) = await RequireTargetAsync();
        await using var server = await DistroServer.StartAsync(distro, nvim);
        await using var stream = await NvimTransport.ConnectAsync(NvimAddress.Parse(server.Address), TimeSpan.FromSeconds(10));
        var rpc = new Rpc.RpcConnection(stream, stream, null);
        rpc.Start();
        var result = await rpc.RequestAsync("nvim_eval", "1 + 41").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(42, result.IntValue);
    }
}
