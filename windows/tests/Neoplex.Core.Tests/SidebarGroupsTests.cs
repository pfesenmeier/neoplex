using Neoplex.Core.Nvim;

namespace Neoplex.Core.Tests;

public class SidebarGroupsTests
{
    private static ServerIdentity Git(string repo, string? worktree, string? refName) =>
        new($"C:/src/{worktree ?? repo}", Vcs: "git", Repo: repo, Worktree: worktree, Ref: refName);

    [Fact]
    public void GroupsByRepoThenHostWithOtherServersLast()
    {
        List<SidebarGroups.Server> servers =
        [
            new(null, "scratch"),
            new(null, "neoplex", Git("neoplex", null, "main")),
            new("ubuntu", "api", Git("api", null, "main")),
            new(null, "neoplex · neoplex.w8", Git("neoplex", "neoplex.w8", "w8")),
            new("ubuntu", "~"),
        ];
        var groups = SidebarGroups.Build(servers);
        Assert.Equal(["neoplex", "ubuntu ▸ api", "Other", "ubuntu"], groups.Select(g => g.Header));
        Assert.Equal([new(1, "neoplex", "main"), new(3, "neoplex.w8", "w8")], groups[0].Rows);
        Assert.Equal([new SidebarGroups.Row(0, "scratch", null)], groups[2].Rows);
        Assert.Equal([new SidebarGroups.Row(4, "~", null)], groups[3].Rows);
    }

    [Fact]
    public void JjMainWorkspaceIsDefault()
    {
        var identity = new ServerIdentity("/src/neoplex", Vcs: "jj", Repo: "neoplex");
        Assert.Equal("default", SidebarGroups.WorkspaceName(identity));
    }

    [Fact]
    public void RowsThatReadTheSameGetTheirPid()
    {
        List<SidebarGroups.Server> servers =
        [
            new(null, "neoplex", Git("neoplex", null, "main"), 10),
            new(null, "neoplex", Git("neoplex", null, "main"), 11),
            new(null, "neoplex", Git("neoplex", null, "dev"), 12),
        ];
        Assert.Equal(["neoplex (pid 10)", "neoplex (pid 11)", "neoplex"],
            SidebarGroups.Build(servers)[0].Rows.Select(r => r.Name));
    }
}
