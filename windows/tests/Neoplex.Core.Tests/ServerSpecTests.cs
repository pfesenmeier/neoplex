using Neoplex.Core.Nvim;

namespace Neoplex.Core.Tests;

/// <summary>The + popover's pieces that need no window: container list, folder paths and recent servers.</summary>
public class ServerSpecTests
{
    [Fact]
    public void ReadsTheContainerList()
    {
        // As wslc container list --all --format json prints it: one object per line.
        const string list = """
            {"ID":"ada1a03ea09d","Names":"neoplex-porttest","State":"running","Status":"Up 4 hours"}
            {"ID":"09301f04c5a8","Names":"b-stopped","State":"exited","Status":"Exited (0)"}
            {"ID":"3ffd2fb73a0c","Names":"/neoplex-dev,alias","State":"running"}
            not json
            {"ID":"x"}
            """;
        Assert.Equal(
            [new("neoplex-dev", true), new("neoplex-porttest", true), new("b-stopped", false)],
            Wslc.ParseContainerList(list));
        Assert.Equal([new("a", false)], Wslc.ParseContainerList("""[{"Names":"a","State":"created"}]"""));
        Assert.Empty(Wslc.ParseContainerList(""));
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

    [Fact]
    public void ComparesWindowsFoldersLooselyAndContainerFoldersExactly()
    {
        Assert.True(new ServerSpec(null, @"C:\Src\Neoplex\").SameAs(new ServerSpec(null, "c:/src/neoplex")));
        Assert.True(new ServerSpec("Dev", "/src/x/").SameAs(new ServerSpec("dev", "/src/x")));
        Assert.False(new ServerSpec("dev", "/src/X").SameAs(new ServerSpec("dev", "/src/x")));
        Assert.False(new ServerSpec(null, "/src/x").SameAs(new ServerSpec("dev", "/src/x")));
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

            recent.Add(new ServerSpec(null, @"C:\src\a"));
            recent.Add(new ServerSpec("dev", "/src/b"));
            recent.Add(new ServerSpec(null, @"c:\src\a\"));
            Assert.Equal([new ServerSpec(null, @"c:\src\a\"), new ServerSpec("dev", "/src/b")], RecentServers.Load(path).Items);

            for (int i = 0; i < RecentServers.Limit + 5; i++) recent.Add(new ServerSpec("dev", $"/src/{i}"));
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
}
