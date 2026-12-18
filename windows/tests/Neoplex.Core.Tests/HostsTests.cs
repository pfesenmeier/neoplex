using Neoplex.Core.Nvim;

namespace Neoplex.Core.Tests;

/// <summary>Addresses that say their host, and the bridge names between Windows and WSL.</summary>
public class HostsTests
{
    [Fact]
    public void ParsesWslAddresses()
    {
        var a = Assert.IsType<NvimAddress.Wsl>(NvimAddress.Parse("wsl://Ubuntu-24.04/run/user/1000/nvim.12.0"));
        Assert.Equal("Ubuntu-24.04", a.Distro);
        Assert.Equal("/run/user/1000/nvim.12.0", a.Path);
        Assert.Equal("/run/user/1000/nvim.12.0", a.Native);
        Assert.Equal("nvim.12.0", a.Name);
        Assert.Equal(HostId.Wsl("ubuntu-24.04"), Hosts.For(a).Id);
        Assert.Equal(HostId.Windows, Hosts.For("//./pipe/nvim.1.0").Id);
        Assert.Equal(HostId.Windows, Hosts.For("127.0.0.1:7700").Id);
        // The container scheme is gone.
        Assert.IsType<NvimAddress.UnixSocket>(NvimAddress.Parse("wslc://dev/tmp/nvim.sock"));
    }

    [Fact]
    public void HostIdsReadAndWriteTheirText()
    {
        Assert.Equal(HostId.Windows, HostId.Parse("Windows"));
        Assert.Equal(HostId.Wsl("Ubuntu"), HostId.Parse("wsl:Ubuntu"));
        Assert.Equal("wsl:Ubuntu", HostId.Wsl("Ubuntu").ToString());
        Assert.Null(HostId.Parse("wsl:"));
        Assert.Null(HostId.Parse("mac"));
    }

    [Fact]
    public void QualifiesWhatAServerReports()
    {
        var ubuntu = HostId.Wsl("Ubuntu");
        // A socket a WSL server names is a socket in its distro.
        Assert.Equal("wsl://Ubuntu/run/user/1000/nvim.12.0", NvimAddress.Qualify("/run/user/1000/nvim.12.0", ubuntu));
        // A bridge socket is the Windows pipe behind it.
        Assert.Equal("//./pipe/nvim.4242.0", NvimAddress.Qualify("/run/user/1000/neoplex/win/nvim.4242.0", ubuntu));
        // A bridge pipe is the WSL socket behind it.
        Assert.Equal("wsl://Ubuntu/run/user/1000/nvim.12.0",
            NvimAddress.Qualify(@"\\.\pipe\neoplex.wsl.Ubuntu+run+user+1000+nvim.12.0", HostId.Windows));
        // Windows addresses stay as they are; every-address TCP becomes loopback.
        Assert.Equal(@"\\.\pipe\nvim.12.0", NvimAddress.Qualify(@"\\.\pipe\nvim.12.0", HostId.Windows));
        Assert.Equal("127.0.0.1:7700", NvimAddress.Qualify("0.0.0.0:7700", ubuntu));
        Assert.Equal("/tmp/x.sock", NvimAddress.Qualify("/tmp/x.sock", HostId.Windows));
    }

    [Fact]
    public void BridgeNamesRoundTrip()
    {
        const string target = "wsl://Ubuntu-24.04/run/user/1000/nvim.123.0";
        var name = WslPipeBridge.PipeNameFor(target)!;
        Assert.Equal("neoplex.wsl.Ubuntu-24.04+run+user+1000+nvim.123.0", name);
        Assert.Equal(target, WslPipeBridge.TargetOf(name));
        Assert.Null(WslPipeBridge.PipeNameFor("wsl://Ubuntu/tmp/a+b"));
        Assert.Null(WslPipeBridge.TargetOf("nvim.1.0"));
        // Kept out of the Windows scan, which only takes nvim* pipes.
        Assert.False(name.StartsWith("nvim", StringComparison.OrdinalIgnoreCase));

        Assert.Equal("//./pipe/nvim.4242.0", WslSocketBridge.PipeOf("/run/user/1000/neoplex/win/nvim.4242.0"));
        Assert.Null(WslSocketBridge.PipeOf("/run/user/1000/nvim.4242.0"));
        Assert.Equal("nvim.4242.0", WslSocketBridge.NameFor(@"\\.\pipe\nvim.4242.0"));
        Assert.Null(WslSocketBridge.NameFor(@"\\.\pipe\x y"));
        Assert.Null(WslSocketBridge.NameFor(@"\\host\pipe\nvim.1.0"));
    }

    [Fact]
    public void ANewServerTakesTheSettingsUnlessToldOtherwise()
    {
        var settings = new AppSettings { DefaultServer = new ServerSpec(HostId.Wsl("Ubuntu"), "~/src", "/opt/nvim") };
        var none = new Neoplex.Core.Nvim.ServerSpec(HostId.Wsl("Ubuntu"), "~/src", "/opt/nvim");
        Assert.Equal(none, NewSpec(null, null, null, settings));
        // Another host takes neither the folder nor the nvim; --nvim is nvim.exe's.
        Assert.Equal(new ServerSpec(HostId.Windows, "", @"C:\nvim.exe"), NewSpec(HostId.Windows, null, @"C:\nvim.exe", settings));
        // A Windows folder is translated for the distro.
        Assert.Equal(new ServerSpec(HostId.Wsl("Ubuntu"), "/mnt/c/src", "/opt/nvim"), NewSpec(null, @"C:\src", @"C:\nvim.exe", settings));
    }

    /// <summary>The App's rule (AppArguments.NewServerSpec), repeated here since the App isn't referenced.</summary>
    private static ServerSpec NewSpec(HostId? host, string? folder, string? nvim, AppSettings settings)
    {
        var fallback = settings.DefaultServer;
        var h = host ?? fallback.Host;
        bool same = h == fallback.Host;
        var f = folder is { } given ? Hosts.Get(h).FromWindowsPath(given) ?? "" : same ? fallback.Folder : "";
        var n = (h.IsWindows ? nvim : null) ?? (same ? fallback.Nvim : null);
        return new ServerSpec(h, f, n);
    }
}
