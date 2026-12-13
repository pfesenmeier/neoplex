namespace Neoplex.Core.Nvim;

/// <summary>One git worktree or jj workspace of a repo.</summary>
/// <param name="Name">The folder's name for git; the workspace's name for jj.</param>
/// <param name="Path">Its folder, as git or jj prints it on the server.</param>
/// <param name="Ref">The git branch, or a short sha when detached; null for jj.</param>
/// <param name="IsMain">The main checkout, or jj's default workspace.</param>
public sealed record Worktree(string Name, string Path, string? Ref, bool IsMain);

/// <summary>
/// The git and jj commands for listing and adding worktrees and workspaces,
/// and reading their output (docs/design/server-identity-and-restore.md, part 4).
/// The commands run on the tab's own server through <see cref="NvimClient.RunAsync"/>.
/// </summary>
public static class Worktrees
{
    /// <summary>"workspace" for jj, "worktree" for git, for menu text.</summary>
    public static string Noun(string? vcs) => vcs == "jj" ? "workspace" : "worktree";

    public static IReadOnlyList<string> ListCommand(string vcs) => vcs == "jj"
        // --ignore-working-copy: don't snapshot or take jj's lock just to list.
        ? ["jj", "workspace", "list", "--ignore-working-copy", "-T", "name ++ \"\\t\" ++ self.root() ++ \"\\n\""]
        : ["git", "worktree", "list", "--porcelain"];

    /// <summary>The local branches, so the dialog knows whether a name is new.</summary>
    public static IReadOnlyList<string> BranchesCommand { get; } =
        ["git", "for-each-ref", "--format=%(refname:short)", "refs/heads"];

    public static IReadOnlyList<Worktree> Parse(string vcs, string output) =>
        vcs == "jj" ? ParseJj(output) : ParseGit(output);

    /// <summary>
    /// Reads <c>git worktree list --porcelain</c>: blocks split by blank lines,
    /// the main worktree first. A bare repo's own entry has no checkout, so it's left out.
    /// </summary>
    public static IReadOnlyList<Worktree> ParseGit(string porcelain)
    {
        var list = new List<Worktree>();
        bool first = true;
        foreach (var block in porcelain.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            string? path = null, branch = null, head = null;
            bool bare = false;
            foreach (var line in block.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("worktree ", StringComparison.Ordinal)) path = line["worktree ".Length..];
                else if (line.StartsWith("branch ", StringComparison.Ordinal)) branch = line["branch ".Length..];
                else if (line.StartsWith("HEAD ", StringComparison.Ordinal)) head = line["HEAD ".Length..];
                else if (line == "bare") bare = true;
            }
            bool isMain = first;
            first = false;
            if (path is null || bare) continue;
            var refName = branch is not null
                ? branch.StartsWith("refs/heads/", StringComparison.Ordinal) ? branch["refs/heads/".Length..] : branch
                : head is { Length: >= 7 } ? head[..7] : head;
            list.Add(new Worktree(FolderPath.Name(path), path, refName, isMain));
        }
        return list;
    }

    /// <summary>Reads the <c>name\troot</c> lines of <see cref="ListCommand"/> for jj.</summary>
    public static IReadOnlyList<Worktree> ParseJj(string output) =>
        output.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t', 2))
            .Where(parts => parts.Length == 2 && parts[0].Length > 0)
            .Select(parts => new Worktree(parts[0], parts[1], null, parts[0] == "default"))
            .ToList();

    /// <summary>
    /// The command that makes a worktree or workspace. git: an existing branch
    /// is checked out (<c>git worktree add &lt;path&gt; &lt;branch&gt;</c>), a new
    /// one is made from <paramref name="revision"/> (<c>-b</c>). jj: a workspace
    /// named <paramref name="name"/> whose working copy starts on <paramref name="revision"/>.
    /// </summary>
    public static IReadOnlyList<string> AddCommand(string vcs, string name, string path, string revision, bool branchExists)
    {
        if (vcs == "jj") return ["jj", "workspace", "add", "--name", name, "-r", revision, path];
        if (branchExists) return ["git", "worktree", "add", path, name];
        return ["git", "worktree", "add", "-b", name, path, revision];
    }

    /// <summary>
    /// Where a new worktree goes by default: next to the main checkout, as
    /// <c>&lt;parent&gt;/&lt;repo&gt;.&lt;name&gt;</c> (WQ25), in the server's own path
    /// style: backslashes for a Windows server.
    /// </summary>
    public static string DefaultPath(ServerIdentity identity, string name)
    {
        var main = (identity.Main ?? identity.Root ?? identity.Cwd).Replace('\\', '/').TrimEnd('/');
        int cut = main.LastIndexOf('/');
        var parent = cut > 0 ? main[..cut] : cut == 0 ? "" : main;
        var repo = identity.Repo ?? FolderPath.Name(main);
        var path = $"{parent}/{repo}.{FolderName(name)}";
        return IsWindowsPath(main) ? path.Replace('/', '\\') : path;
    }

    /// <summary>A branch or workspace name made safe for one folder name: <c>feat/x</c> is <c>feat-x</c>.</summary>
    public static string FolderName(string name)
    {
        var invalid = new HashSet<char>(['/', '\\', ':', '*', '?', '"', '<', '>', '|', ' ']);
        return new string(name.Trim().Select(c => invalid.Contains(c) || char.IsControl(c) ? '-' : c).ToArray());
    }

    /// <summary>A path with a drive letter or a UNC prefix.</summary>
    public static bool IsWindowsPath(string path) =>
        path.Length >= 2 && path[1] == ':' || path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>A command as one line to show, with arguments that need it in double quotes.</summary>
    public static string Display(IReadOnlyList<string> command) =>
        string.Join(' ', command.Select(a => a.Length == 0 || a.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or '+')
            ? "\"" + a.Replace("\"", "\\\"") + "\""
            : a));
}
