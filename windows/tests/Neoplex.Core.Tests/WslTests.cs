using Neoplex.Core.MsgPack;
using Neoplex.Core.Nvim;

namespace Neoplex.Core.Tests;

/// <summary>The WSL host's pieces that need no distro: wsl.exe output and paths.</summary>
public class WslParsingTests
{
    [Fact]
    public void ReadsTheDistroList()
    {
        // As wsl.exe writes it once decoded: a BOM, CRLF line ends, a trailing blank line.
        Assert.Equal(["Ubuntu-24.04", "Debian"], WslExe.ParseDistroList("\uFEFFUbuntu-24.04\r\nDebian\r\n\r\n"));
        Assert.Empty(WslExe.ParseDistroList(""));
        Assert.True(Hosts.IsHelperDistro("docker-desktop-data"));
        Assert.False(Hosts.IsHelperDistro("Ubuntu"));
    }

    [Fact]
    public void ReadsTheNvimLookup()
    {
        Assert.Equal("/home/me/.local/bin/nvim", WslExe.ParseNvimLookup("Welcome!\n__NEOPLEX_NVIM__\n/home/me/.local/bin/nvim\n"));
        Assert.Null(WslExe.ParseNvimLookup("__NEOPLEX_NVIM__\n"));
        Assert.Null(WslExe.ParseNvimLookup("bash: oops\n"));
    }

    [Fact]
    public void KeepsWhatTheLoginShellChanged()
    {
        var output =
            "__NEOPLEX_BASE__\0PATH=/usr/bin\0HOME=/home/me\0WSL_INTEROP=/run/WSL/1_interop\0"
            + "Welcome to Ubuntu!\n__NEOPLEX_NVIM__\n/home/me/.local/bin/nvim\n__NEOPLEX_ENV__\n"
            + "PATH=/home/me/.local/bin:/usr/bin\0HOME=/home/me\0EDITOR=nvim\0WSL_INTEROP=/run/WSL/2_interop\0SHLVL=2\0MULTI=a\nb\0";
        var login = WslExe.ParseLogin(output)!;
        Assert.Equal("/home/me/.local/bin/nvim", login.Nvim);
        // Unchanged, per-session and multi-line variables stay out.
        Assert.Equal([("PATH", "/home/me/.local/bin:/usr/bin"), ("EDITOR", "nvim")], login.Environment);
        Assert.Null(WslExe.ParseLogin("__NEOPLEX_BASE__\0PATH=/usr/bin\0__NEOPLEX_NVIM__\n__NEOPLEX_ENV__\nPATH=/usr/bin\0"));
    }

    [Theory]
    [InlineData(@"C:\src\x.rs", "/mnt/c/src/x.rs")]
    [InlineData(@"d:\", "/mnt/d/")]
    [InlineData("C:", "/mnt/c/")]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\me\x.rs", "/home/me/x.rs")]
    [InlineData(@"\\wsl$\ubuntu\home\me", "/home/me")]
    [InlineData(@"\\wsl.localhost\Debian\home\me", null)]
    [InlineData(@"\\server\share\x", null)]
    [InlineData("/etc/hosts", "/etc/hosts")]
    [InlineData("~/src", "~/src")]
    [InlineData(@"src\x.rs", "src/x.rs")]
    public void TranslatesWindowsPaths(string windows, string? linux) =>
        Assert.Equal(linux, Hosts.Wsl("Ubuntu").FromWindowsPath(windows));

    [Theory]
    [InlineData("/mnt/c/src/x.rs", @"C:\src\x.rs")]
    [InlineData("/mnt/d", @"D:\")]
    [InlineData("/home/me/src", @"\\wsl.localhost\Ubuntu\home\me\src")]
    [InlineData("~/src", null)]
    public void TranslatesLinuxPathsForWindows(string linux, string? windows) =>
        Assert.Equal(windows, Hosts.Wsl("Ubuntu").ToWindowsPath(linux));

    [Fact]
    public void ReadsTheServerList()
    {
        var list = MsgPackValue.Array(
            MsgPackValue.Map(("addr", "/run/user/1000/nvim.10.0"), ("pid", 10), ("active", 5)),
            MsgPackValue.Map(("addr", "/run/user/1000/nvim.20.0"), ("pid", 20), ("active", 9),
                ("identity", MsgPackValue.Map(("cwd", "/home/me/src/neoplex"), ("repo", "neoplex")))),
            MsgPackValue.Map(("pid", 30)));
        var output = "profile noise\n" + Convert.ToBase64String(MsgPackWriter.Encode(list)) + "\n";
        var servers = WslExe.ParseServers(output);
        // Most recently active first; an entry without an address is dropped.
        Assert.Equal(["/run/user/1000/nvim.20.0", "/run/user/1000/nvim.10.0"], servers.Select(s => s.Address));
        Assert.Equal("neoplex", servers[0].Identity?.Repo);
        Assert.Null(servers[1].Identity);
        Assert.Empty(WslExe.ParseServers(""));
        Assert.Empty(WslExe.ParseServers("not base64!"));
    }
}

/// <summary>
/// The WSL host against a real distro: NEOPLEX_TEST_DISTRO, or the default one.
/// Skipped without WSL, or when the distro's login shell has no nvim.
/// </summary>
public class WslTests
{
    private static readonly Lazy<Task<string?>> Target = new(async () =>
    {
        if (!Hosts.WslInstalled) return null;
        var distro = Environment.GetEnvironmentVariable("NEOPLEX_TEST_DISTRO") is { Length: > 0 } wanted
            ? wanted
            : (await Hosts.DistrosAsync()).FirstOrDefault()?.Distro;
        if (distro is null) return null;
        return await Hosts.Wsl(distro).FindNvimAsync() is null ? null : distro;
    });

    internal static async Task<string> RequireDistroAsync()
    {
        var distro = await Target.Value;
        Assert.SkipWhen(distro is null, "no WSL distro with nvim");
        return distro!;
    }

    private static NvimClient WslChild(string distro) => new(new NvimClient.Options
    {
        Spec = new ServerSpec(HostId.Wsl(distro), ""),
        ExtraArguments = ["--clean"],
    });

    [Fact]
    public async Task StartsListsAndReachesServersInTheDistro()
    {
        var distro = await RequireDistroAsync();
        // An embedded nvim in the distro, as a new server starts there.
        using var child = WslChild(distro);
        await child.StartAsync().WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.True(child.Info!.InWsl);
        var address = child.Address!;
        Assert.StartsWith($"wsl://{distro}/", address);
        Assert.Equal("linux", (await child.Rpc.RequestAsync("nvim_exec_lua", "return vim.uv.os_uname().sysname:lower()", MsgPackValue.EmptyArray)).StringValue);

        // Discovery without a server finds it beside Windows' servers, with its identity.
        var servers = await ServerDiscovery.ListAsync(null, TestContext.Current.CancellationToken);
        var found = Assert.Single(servers, s => s.Address == address);
        Assert.NotNull(found.Identity);
        Assert.Equal(HostId.Wsl(distro), found.Host);

        // And its address is reached through the relay.
        using var second = new NvimClient(new NvimClient.Options { Server = address, ConnectRetry = TimeSpan.FromSeconds(5) });
        await second.StartAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(child.Info.Pid, second.Info!.Pid);
    }

    [Fact]
    public async Task NvimExeConnectsToAWslServerThroughABridgePipe()
    {
        var distro = await RequireDistroAsync();
        NvimSessionTests.SkipWithoutNvim();
        using var child = WslChild(distro);
        await child.StartAsync().WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        var address = child.Address!;

        using var h = new NvimSessionTests.Harness();
        await h.Session.StartAsync();
        h.WaitForModel(m => m.Grids.ContainsKey(1), "nvim.exe's frame");
        // :connect typed into nvim.exe, with the bridge pipe for the WSL server.
        h.Session.Connect(address);
        // nvim reports the pipe; Neoplex goes straight to the socket behind it.
        Assert.Equal(new NvimSession.Move.Connect(address), h.Next<NvimSession.Event.Moving>().Move);
        Assert.Equal(address, h.Next<NvimSession.Event.Attached>().Address);
        Assert.Equal("Linux", (await h.Lua("return vim.uv.os_uname().sysname")).StringValue);
        Assert.Equal(child.Info!.Pid, h.Session.Current!.Info!.Pid);
    }

    [Fact]
    public async Task WslNvimConnectsToAWindowsServerThroughABridgeSocket()
    {
        var distro = await RequireDistroAsync();
        NvimSessionTests.SkipWithoutNvim();
        using var windows = new NvimSessionTests.Harness();
        await windows.Session.StartAsync();
        windows.WaitForModel(m => m.Grids.ContainsKey(1), "nvim.exe's frame");
        var pipe = windows.Session.Current!.Address!;

        using var h = new NvimSessionTests.Harness(host: HostId.Wsl(distro));
        await h.Session.StartAsync().WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        h.WaitForModel(m => m.Grids.ContainsKey(1), "the WSL server's frame");

        // The distro's bridge makes the socket on request.
        string? socket = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline && (socket = HostBridges.Shared.ReachableFrom(HostId.Wsl(distro), pipe)) is null)
            await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.NotNull(socket);
        Assert.Contains(WslSocketBridge.Folder, socket);

        // nvim in the distro sees the bridge as a peer, by the Windows server's pid.
        var peers = await h.Lua("return vim.tbl_map(function(s) return s.pid end, vim.fn.serverlist({info = true}))");
        Assert.Contains(peers.ArrayValue!, p => p.IntValue == windows.Session.Current!.Info!.Pid);

        h.Session.Connect(pipe);
        h.Next<NvimSession.Event.Moving>();
        // The bridge socket maps back to the pipe, so Neoplex connects directly.
        var attached = h.Next<NvimSession.Event.Attached>().Address;
        Assert.Equal(NvimAddress.Parse(pipe).Name, NvimAddress.Parse(attached!).Name);
        Assert.Equal("Windows_NT", (await h.Lua("return vim.uv.os_uname().sysname")).StringValue);
    }
}
