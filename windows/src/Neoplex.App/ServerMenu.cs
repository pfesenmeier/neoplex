using Neoplex.Core.Nvim;

namespace Neoplex.App;

/// <summary>How servers read in the server picker.</summary>
public static class ServerMenu
{
    /// <summary>
    /// A server in a repo, after the repo's name: the worktree or workspace
    /// and the ref, or for the main checkout just the ref (<c>main</c>).
    /// </summary>
    public static string InRepoText(ServerIdentity identity)
    {
        var where = identity.Worktree ?? (identity.Ref is null ? (identity.Vcs == "jj" ? "default" : "main checkout") : null);
        return string.Join(" · ", new[] { where, identity.Ref }.OfType<string>());
    }
}
