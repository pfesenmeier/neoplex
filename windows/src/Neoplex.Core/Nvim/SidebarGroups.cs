namespace Neoplex.Core.Nvim;

/// <summary>
/// How a window's servers are grouped in its sidebar (docs/design/sidebar.md):
/// one group per repo and host, then servers outside any repo, one group per
/// host. Two levels at most: a group header, then one row per server.
/// </summary>
public static class SidebarGroups
{
    /// <summary>One server's facts, in the window's order.</summary>
    /// <param name="Host">Where a server that isn't local runs; null for a local one.</param>
    /// <param name="Name">The label outside a repo: the folder, <c>~</c>, or a starting server's label.</param>
    public sealed record Server(string? Host, string Name, ServerIdentity? Identity = null, int? Pid = null);

    /// <param name="Index">The server's index in the list given to <see cref="Build"/>.</param>
    /// <param name="Ref">The branch or short sha, shown as a chip; null outside a repo.</param>
    public sealed record Row(int Index, string Name, string? Ref);

    public sealed record Group(string Header, IReadOnlyList<Row> Rows);

    /// <summary>
    /// Groups <paramref name="servers"/>: repos in the order their first
    /// server appears, then the rest, keeping the window's order inside a
    /// group. A row in a repo shows its worktree or workspace (<c>default</c>
    /// for jj's main one, the repo's name for git's), and two rows that would
    /// read the same get their pid.
    /// </summary>
    public static List<Group> Build(IReadOnlyList<Server> servers)
    {
        var inRepo = Enumerable.Range(0, servers.Count).Where(i => servers[i].Identity?.Repo is not null)
            .GroupBy(i => (servers[i].Host, servers[i].Identity!.Repo!))
            .Select(g => new Group(TabLabels.Label(g.Key.Host, g.Key.Item2),
                Disambiguate(servers, g.Select(i => new Row(i, WorkspaceName(servers[i].Identity!), servers[i].Identity!.Ref)).ToList())));
        var other = Enumerable.Range(0, servers.Count).Where(i => servers[i].Identity?.Repo is null)
            .GroupBy(i => servers[i].Host)
            .Select(g => new Group(g.Key ?? "Other", Disambiguate(servers, g.Select(i => new Row(i, servers[i].Name, null)).ToList())));
        return [.. inRepo, .. other];
    }

    /// <summary>The worktree or workspace's name, or for the main checkout <c>default</c> (jj) or the repo's name (git).</summary>
    public static string WorkspaceName(ServerIdentity identity) =>
        identity.Worktree ?? (identity.Vcs == "jj" ? "default" : identity.Repo ?? identity.Name);

    private static List<Row> Disambiguate(IReadOnlyList<Server> servers, List<Row> rows)
    {
        var shared = rows.GroupBy(r => (r.Name, r.Ref)).Where(g => g.Count() > 1).SelectMany(g => g).ToHashSet();
        return rows.Select(r => shared.Contains(r) && servers[r.Index].Pid is int pid ? r with { Name = $"{r.Name} (pid {pid})" } : r).ToList();
    }
}
