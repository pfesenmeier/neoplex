using Neoplex.Core.MsgPack;

namespace Neoplex.Core.Nvim;

/// <summary>
/// Where a server is working, as Lua/identity.lua reports it from inside nvim.
/// Paths use forward slashes,
/// in the server's own style.
/// </summary>
/// <param name="Cwd">The server's global cwd, not one window's :lcd.</param>
/// <param name="Root">The nearest folder with .jj or .git, or null outside a repo.</param>
/// <param name="Main">The main checkout's folder (a bare git repo's own folder), which new worktrees go next to.</param>
/// <param name="Vcs">"jj" or "git".</param>
/// <param name="Repo">The repo's name: the main checkout's folder name.</param>
/// <param name="Worktree">The git worktree or jj workspace's folder name; null for the main checkout.</param>
/// <param name="Ref">The git branch, or a short sha for a detached HEAD. Null for jj for now.</param>
public sealed record ServerIdentity(
    string Cwd,
    string? Home = null,
    string? Root = null,
    string? Vcs = null,
    string? Repo = null,
    string? Worktree = null,
    string? Ref = null,
    string? Main = null)
{
    public bool IsHelper { get; init; }

    /// <summary>Reads the map identity.lua returns; null when it has no cwd.</summary>
    public static ServerIdentity? Parse(MsgPackValue value)
    {
        if (value["cwd"]?.StringValue is not { Length: > 0 } cwd) return null;
        static string? Text(MsgPackValue? v) => v?.StringValue is { Length: > 0 } s ? s : null;
        return new ServerIdentity(cwd, Text(value["home"]), Text(value["root"]), Text(value["vcs"]),
            Text(value["repo"]), Text(value["worktree"]), Text(value["ref"]), Text(value["main"]))
            { IsHelper = value["helper"]?.BoolValue == true };
    }

    /// <summary>
    /// The short name for a tab: <c>repo</c> for a main checkout,
    /// <c>repo · worktree</c> for another worktree or workspace, and outside
    /// a repo the cwd's folder name, or <c>~</c> for the home folder.
    /// </summary>
    public string Name
    {
        get
        {
            if (Repo is not null) return Worktree is null ? Repo : $"{Repo} · {Worktree}";
            if (Home is not null && SamePath(Cwd, Home)) return "~";
            var trimmed = Cwd.TrimEnd('/');
            int slash = trimmed.LastIndexOf('/');
            var folder = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
            return folder.Length > 0 ? folder : Cwd;
        }
    }

    /// <summary>
    /// The lines of a tab's tooltip: repo, worktree and ref; then the root,
    /// and the cwd when it differs.
    /// </summary>
    public IEnumerable<string> Details()
    {
        if (Repo is not null)
            yield return string.Join(" · ", new[] { Repo, Worktree, Ref }.OfType<string>());
        if (Root is not null) yield return Root;
        if (Root is null || !SamePath(Root, Cwd)) yield return Cwd;
    }

    /// <summary>
    /// Compares paths the way the server's file system does: a Windows path
    /// (a drive letter or UNC) without case, a Linux one exactly.
    /// </summary>
    public static bool SamePath(string a, string b)
    {
        a = a.Replace('\\', '/').TrimEnd('/');
        b = b.Replace('\\', '/').TrimEnd('/');
        bool windows = a.Length >= 2 && a[1] == ':' || a.StartsWith("//", StringComparison.Ordinal);
        return string.Equals(a, b, windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}

/// <summary>The title-bar tab labels for a window's servers.</summary>
public static class TabLabels
{
    /// <summary>One tab's facts, for labelling.</summary>
    /// <param name="Host">Where a server that isn't on Windows runs (a distro's name); null for a Windows one.</param>
    /// <param name="Name">The short name, usually <see cref="ServerIdentity.Name"/>.</param>
    public sealed record Tab(string? Host, string Name, string? Ref = null, int? Pid = null);

    /// <summary>The full label: <c>host ▸ name</c>, or just the name for a local server.</summary>
    public static string Label(string? host, string name) => host is null ? name : $"{host} ▸ {name}";

    /// <summary>
    /// The name each tab shows. Tabs that would share a label get their ref
    /// added, then their pid if that isn't enough.
    /// </summary>
    public static List<string> Names(IReadOnlyList<Tab> tabs)
    {
        var names = tabs.Select(t => t.Name).ToList();
        Disambiguate(tabs, names, t => t.Ref);
        Disambiguate(tabs, names, t => t.Ref is null
            ? t.Pid is int p ? $"pid {p}" : null
            : t.Pid is int q ? $"{t.Ref}, pid {q}" : null);
        return names;
    }

    /// <summary>Gives every tab whose label is shared the suffix <paramref name="suffix"/> returns, when it has one.</summary>
    private static void Disambiguate(IReadOnlyList<Tab> tabs, List<string> names, Func<Tab, string?> suffix)
    {
        var shared = Enumerable.Range(0, tabs.Count)
            .GroupBy(i => Label(tabs[i].Host, names[i]), StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .SelectMany(g => g)
            .ToList();
        foreach (int i in shared)
            if (suffix(tabs[i]) is { } s) names[i] = $"{tabs[i].Name} ({s})";
    }
}
