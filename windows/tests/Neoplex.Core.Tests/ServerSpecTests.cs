using Neoplex.Core.Nvim;

namespace Neoplex.Core.Tests;

/// <summary>The + dialog's pieces that need no window: folder paths and recent servers.</summary>
public class ServerSpecTests
{
    [Fact]
    public void RecentFoldersMatchTheCurrentDirectoryOnlyOnTheSameHost()
    {
        var windows = new ServerSpec(HostId.Windows, @"C:\Users\me\Docs\");
        Assert.True(windows.MatchesWorkspace(HostId.Windows, new ServerIdentity("c:/users/me/docs")));
        var linux = new ServerSpec(HostId.Wsl("Ubuntu"), "~/src");
        var current = new ServerIdentity("/home/dev/src", "/home/dev");
        Assert.True(linux.MatchesWorkspace(linux.Host, current));
        Assert.False(linux.MatchesWorkspace(HostId.Wsl("Debian"), current));
        Assert.False(linux.MatchesWorkspace(linux.Host, current with { Cwd = "/home/dev/Src" }));
    }

    [Fact]
    public void ExpandsHomeOnlyForTildeAlone()
    {
        Assert.Equal("/home/dev", FolderPath.ExpandHome("~", "/home/dev", windows: false));
        Assert.Equal("/home/dev/src", FolderPath.ExpandHome("~/src", "/home/dev/", windows: false));
        Assert.Equal("~bob/src", FolderPath.ExpandHome("~bob/src", "/home/dev", windows: false));
        Assert.Equal(@"C:\Users\me\src", FolderPath.ExpandHome(@"~\src", @"C:\Users\me", windows: true));
        Assert.Equal(@"C:\Users\me\src", FolderPath.ExpandHome("~/src", @"C:\Users\me", windows: true));
        // A container path never takes a backslash as a separator.
        Assert.Equal(@"~\src", FolderPath.ExpandHome(@"~\src", "/home/dev", windows: false));
    }

    [Fact]
    public void SplitsWhatIsTypedForCompletion()
    {
        Assert.Equal(("/src/", "neo"), FolderPath.SplitForCompletion("/src/neo", windows: false));
        Assert.Equal(("/src/", ""), FolderPath.SplitForCompletion("/src/", windows: false));
        Assert.Equal((@"C:\src\", "ne"), FolderPath.SplitForCompletion(@"C:\src\ne", windows: true));
        Assert.Equal(("C:/src/", "ne"), FolderPath.SplitForCompletion("C:/src/ne", windows: true));
        Assert.Equal(("/", @"a\b"), FolderPath.SplitForCompletion(@"/a\b", windows: false));
        Assert.Null(FolderPath.SplitForCompletion("src", windows: false));
    }

    [Fact]
    public void NamesAFolderByItsLastPart()
    {
        Assert.Equal("neoplex", FolderPath.Name("/src/neoplex/"));
        Assert.Equal("neoplex", FolderPath.Name(@"C:\src\neoplex"));
        Assert.Equal("/", FolderPath.Name("/"));
        Assert.Equal("C:", FolderPath.Name(@"C:\"));
    }

    private static readonly HostId Dev = HostId.Wsl("dev");

    [Fact]
    public void ComparesWindowsFoldersLooselyAndLinuxFoldersExactly()
    {
        Assert.True(new ServerSpec(HostId.Windows, @"C:\Src\Neoplex\").SameAs(new ServerSpec(HostId.Windows, "c:/src/neoplex")));
        Assert.True(new ServerSpec(HostId.Wsl("Dev"), "/src/x/").SameAs(new ServerSpec(Dev, "/src/x")));
        Assert.False(new ServerSpec(Dev, "/src/X").SameAs(new ServerSpec(Dev, "/src/x")));
        Assert.False(new ServerSpec(HostId.Windows, "/src/x").SameAs(new ServerSpec(Dev, "/src/x")));
    }

    [Fact]
    public void KeepsRecentServersNewestFirstWithoutRepeats()
    {
        var dir = Directory.CreateTempSubdirectory("neoplex-recent");
        try
        {
            var path = Path.Combine(dir.FullName, "recent.json");
            var recent = RecentServers.Load(path);
            Assert.Empty(recent.Items);

            recent.Add(new ServerSpec(HostId.Windows, @"C:\src\a"));
            recent.Add(new ServerSpec(Dev, "/src/b"));
            recent.Add(new ServerSpec(HostId.Windows, @"c:\src\a\"));
            Assert.Equal([new ServerSpec(HostId.Windows, @"c:\src\a\"), new ServerSpec(Dev, "/src/b")], RecentServers.Load(path).Items);
            Assert.Contains("\"host\": \"wsl:dev\"", File.ReadAllText(path));

            for (int i = 0; i < RecentServers.Limit + 5; i++) recent.Add(new ServerSpec(Dev, $"/src/{i}"));
            var loaded = RecentServers.Load(path).Items;
            Assert.Equal(RecentServers.Limit, loaded.Count);
            Assert.Equal($"/src/{RecentServers.Limit + 4}", loaded[0].Folder);

            File.WriteAllText(path, "broken");
            Assert.Empty(RecentServers.Load(path).Items);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void MigratesRecentServersFromBeforeHosts()
    {
        var dir = Directory.CreateTempSubdirectory("neoplex-recent");
        try
        {
            var path = Path.Combine(dir.FullName, "recent.json");
            // Old entries: no host means Windows; container entries go.
            File.WriteAllText(path, """[{"Container": null, "Folder": "C:\\src\\a"}, {"Container": "neoplex-dev", "Folder": "/src/c"}]""");
            // The old WSL mode kept one file per distro.
            var old = Path.Combine(dir.FullName, "recent-wsl-Ubuntu-24.04.json");
            File.WriteAllText(old, """[{"Folder": "/home/me/src"}]""");

            var items = RecentServers.Load(path).Items;
            Assert.Equal([new ServerSpec(HostId.Windows, @"C:\src\a"), new ServerSpec(HostId.Wsl("Ubuntu-24.04"), "/home/me/src")], items);
            Assert.False(File.Exists(old));
            Assert.Equal(items, RecentServers.Load(path).Items);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void SettingsRoundTripAndMigrateWslMode()
    {
        var path = Path.Combine(Path.GetTempPath(), $"neoplex-settings-{Guid.NewGuid():N}.json");
        try
        {
            Assert.Equal(new AppSettings(), AppSettings.Load(path));
            Assert.Equal(HostId.Windows, AppSettings.Load(path).DefaultServer.Host);

            var wsl = new AppSettings { DefaultServer = new ServerSpec(HostId.Wsl("Ubuntu"), "~/src") };
            Assert.True(wsl.Save(path));
            var text = File.ReadAllText(path);
            Assert.Contains("\"defaultServer\"", text);
            Assert.Contains("\"host\": \"wsl:Ubuntu\"", text);
            Assert.Equal(wsl, AppSettings.Load(path));

            // WSL mode becomes a default server in its distro; Windows mode changes nothing.
            File.WriteAllText(path, """{"host": "Wsl", "distro": "Ubuntu-24.04"}""");
            Assert.Equal(new ServerSpec(HostId.Wsl("Ubuntu-24.04"), ""), AppSettings.Load(path).DefaultServer);
            File.WriteAllText(path, """{"host": "Windows", "distro": "Ubuntu-24.04"}""");
            Assert.Equal(new AppSettings(), AppSettings.Load(path));

            File.WriteAllText(path, "{ not json");
            Assert.Equal(new AppSettings(), AppSettings.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
