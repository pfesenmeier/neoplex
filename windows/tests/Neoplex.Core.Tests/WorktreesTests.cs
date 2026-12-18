using Neoplex.Core.Nvim;

namespace Neoplex.Core.Tests;

public class WorktreesTests
{
    [Fact]
    public void ReadsGitPorcelain()
    {
        var porcelain = """
            worktree C:/src/neoplex
            HEAD 1111111111111111111111111111111111111111
            branch refs/heads/main

            worktree C:/src/neoplex.w8
            HEAD 2222222222222222222222222222222222222222
            branch refs/heads/w8

            worktree C:/src/neoplex.probe
            HEAD 3333333333333333333333333333333333333333
            detached

            """.ReplaceLineEndings("\r\n");
        Assert.Equal(
            [
                new Worktree("neoplex", "C:/src/neoplex", "main", true),
                new Worktree("neoplex.w8", "C:/src/neoplex.w8", "w8", false),
                new Worktree("neoplex.probe", "C:/src/neoplex.probe", "3333333", false),
            ],
            Worktrees.ParseGit(porcelain));
    }

    [Fact]
    public void LeavesOutABareRepo()
    {
        var porcelain = "worktree /src/x.git\nbare\n\nworktree /src/x.feat\nHEAD 1234567890\nbranch refs/heads/feat\n";
        Assert.Equal([new Worktree("x.feat", "/src/x.feat", "feat", false)], Worktrees.ParseGit(porcelain));
    }

    [Fact]
    public void ReadsJjWorkspaces()
    {
        Assert.Equal(
            [new Worktree("default", @"C:\src\jjr", null, true), new Worktree("ws", @"C:\src\jjr.ws", null, false)],
            Worktrees.ParseJj("default\tC:\\src\\jjr\r\nws\tC:\\src\\jjr.ws\r\n"));
    }

    [Fact]
    public void BuildsTheAddCommands()
    {
        Assert.Equal(["git", "worktree", "add", "-b", "feat", "/src/x.feat", "HEAD"], Worktrees.AddCommand("git", "feat", "/src/x.feat", "HEAD", branchExists: false));
        Assert.Equal(["git", "worktree", "add", "/src/x.feat", "feat"], Worktrees.AddCommand("git", "feat", "/src/x.feat", "HEAD", branchExists: true));
        Assert.Equal(["jj", "workspace", "add", "--name", "ws", "-r", "@-", "/src/x.ws"], Worktrees.AddCommand("jj", "ws", "/src/x.ws", "@-", branchExists: false));
    }

    [Theory]
    // Next to the main checkout, also when asked from another worktree.
    [InlineData("C:/src/neoplex", null, "w9", @"C:\src\neoplex.w9")]
    [InlineData("C:/src/neoplex.w8", "C:/src/neoplex", "w9", @"C:\src\neoplex.w9")]
    [InlineData("/home/me/src/neoplex", null, "feat/x", "/home/me/src/neoplex.feat-x")]
    public void PutsNewWorktreesNextToTheMainCheckout(string root, string? main, string name, string expected)
    {
        var identity = new ServerIdentity(root, Root: root, Vcs: "git", Repo: "neoplex", Main: main);
        Assert.Equal(expected, Worktrees.DefaultPath(identity, name));
    }

    [Fact]
    public void ShowsACommandOnOneLine() =>
        Assert.Equal("jj workspace list -T \"name ++ self.root()\" a", Worktrees.Display(["jj", "workspace", "list", "-T", "name ++ self.root()", "a"]));
}
