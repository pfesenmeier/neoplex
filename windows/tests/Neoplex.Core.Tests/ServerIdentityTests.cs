using Neoplex.Core.MsgPack;
using Neoplex.Core.Nvim;

namespace Neoplex.Core.Tests;

public class ServerIdentityTests
{
    [Fact]
    public void ParsesWhatIdentityLuaReturns()
    {
        var value = MsgPackValue.Map(
            ("pid", 42), ("active", 0), ("cwd", "C:/src/neoplex.w8/sub"), ("home", "C:/Users/me"),
            ("root", "C:/src/neoplex.w8"), ("vcs", "git"), ("repo", "neoplex"), ("worktree", "neoplex.w8"), ("ref", "w8"));
        Assert.Equal(new ServerIdentity("C:/src/neoplex.w8/sub", "C:/Users/me", "C:/src/neoplex.w8", "git", "neoplex", "neoplex.w8", "w8"),
            ServerIdentity.Parse(value));
        Assert.Null(ServerIdentity.Parse(MsgPackValue.Map(("pid", 42))));
    }

    [Theory]
    [InlineData("C:/src/neoplex", "neoplex", null, "neoplex")]
    [InlineData("C:/src/neoplex.w8", "neoplex", "neoplex.w8", "neoplex · neoplex.w8")]
    [InlineData("C:/src/scratch", null, null, "scratch")]
    [InlineData("C:/Users/me", null, null, "~")]
    [InlineData("c:/users/ME/", null, null, "~")]
    [InlineData("/", null, null, "/")]
    public void Names(string cwd, string? repo, string? worktree, string name) =>
        Assert.Equal(name, new ServerIdentity(cwd, "C:/Users/me", Repo: repo, Worktree: worktree).Name);

    [Fact]
    public void LinuxPathsCompareExactly()
    {
        Assert.Equal("~", new ServerIdentity("/home/me", "/home/me").Name);
        Assert.Equal("Me", new ServerIdentity("/home/Me", "/home/me").Name);
    }

    [Fact]
    public void DetailsListTheRepoThenPaths()
    {
        var identity = new ServerIdentity("C:/src/neoplex/docs", "C:/Users/me", "C:/src/neoplex", "git", "neoplex", null, "main");
        Assert.Equal(["neoplex · main", "C:/src/neoplex", "C:/src/neoplex/docs"], identity.Details());
        Assert.Equal(["C:/scratch"], new ServerIdentity("C:/scratch").Details());
        Assert.Equal(["neoplex", "C:/src/neoplex"], new ServerIdentity("C:/src/neoplex", Root: "C:/src/neoplex", Repo: "neoplex").Details());
    }

    [Fact]
    public void LabelsPutARemoteHostFirst()
    {
        Assert.Equal("neoplex", TabLabels.Label(null, "neoplex"));
        Assert.Equal("ubuntu ▸ neoplex · w8", TabLabels.Label("ubuntu", "neoplex · w8"));
    }

    [Fact]
    public void SameLabelsGetTheRefThenThePid()
    {
        List<TabLabels.Tab> tabs =
        [
            new(null, "neoplex", "main", 1),
            new(null, "neoplex", "feature", 2),
            new(null, "dotfiles", "main", 3),
            new("ubuntu", "dotfiles", "main", 4),
            new(null, "~", null, 5),
            new(null, "~", null, 6),
            new(null, "scratch", "main", 7),
            new(null, "scratch", "main", 8),
        ];
        Assert.Equal(
            ["neoplex (main)", "neoplex (feature)", "dotfiles", "dotfiles", "~ (pid 5)", "~ (pid 6)", "scratch (main, pid 7)", "scratch (main, pid 8)"],
            TabLabels.Names(tabs));
    }

    [Fact]
    public async Task ProbedServersGetTheirIdentityWithoutLosingTheirPlace()
    {
        var identity = new ServerIdentity("C:/src/neoplex", Repo: "neoplex");
        List<KnownServer> servers = [new("//./pipe/nvim.1.0", 1, Identity: identity), new("ssh://box")];
        // Neither is probed: one already has an identity, and SSH hosts aren't servers yet.
        var probed = await ServerDiscovery.WithIdentities(servers);
        Assert.Equal(servers, probed);
    }
}
