using Microsoft.UI.Xaml.Controls;
using Neoplex.Core.Nvim;

namespace Neoplex.App;

/// <summary>Known servers as menu items, for the + popover.</summary>
public static class ServerMenu
{
    /// <summary>
    /// Adds the servers grouped by repo, each repo a disabled header, then
    /// servers outside any repo under "Other", then SSH hosts after a
    /// separator. Within a group the most recently active come first.
    /// <paramref name="checkedAddress"/> is shown checked and does nothing
    /// when picked.
    /// </summary>
    public static void AddServers(IList<MenuFlyoutItemBase> items, IReadOnlyList<KnownServer> servers, string? checkedAddress, Action<string> pick)
    {
        // GroupBy keeps the order groups first appear in, so the most active repo goes first.
        var groups = servers.Where(s => !s.IsSsh).GroupBy(s => s.Identity?.Repo).ToList();
        var repos = groups.Where(g => g.Key is not null).ToList();
        foreach (var group in repos)
        {
            items.Add(new MenuFlyoutItem { Text = group.Key, IsEnabled = false });
            foreach (var server in group) items.Add(Item(server, InRepoText(server.Identity!), checkedAddress, pick));
        }
        if (groups.FirstOrDefault(g => g.Key is null) is { } other)
        {
            if (repos.Count > 0) items.Add(new MenuFlyoutItem { Text = "Other", IsEnabled = false });
            foreach (var server in other) items.Add(Item(server, server.Identity?.Name ?? server.Name, checkedAddress, pick));
        }

        bool anySsh = false;
        foreach (var server in servers.Where(s => s.IsSsh))
        {
            if (!anySsh)
            {
                anySsh = true;
                items.Add(new MenuFlyoutSeparator());
            }
            items.Add(Item(server, server.Name, checkedAddress, pick));
        }
        if (servers.Count == 0)
            items.Add(new MenuFlyoutItem { Text = "No servers found", IsEnabled = false });
    }

    /// <summary>
    /// A server under its repo's header: the worktree or workspace and the
    /// ref, or for the main checkout just the ref (<c>main</c>).
    /// </summary>
    public static string InRepoText(ServerIdentity identity)
    {
        var where = identity.Worktree ?? (identity.Ref is null ? (identity.Vcs == "jj" ? "default" : "main checkout") : null);
        return string.Join(" · ", new[] { where, identity.Ref }.OfType<string>());
    }

    private static ToggleMenuFlyoutItem Item(KnownServer server, string text, string? checkedAddress, Action<string> pick)
    {
        bool isChecked = server.IsCurrent && checkedAddress is not null
            || checkedAddress is not null && server.Address.Equals(checkedAddress, StringComparison.OrdinalIgnoreCase);
        var item = new ToggleMenuFlyoutItem
        {
            Text = text,
            IsChecked = isChecked,
            // nvim.exe can't :connect ssh:// (Win32-OpenSSH has no ControlMaster); the Ssh host comes later.
            IsEnabled = !server.IsSsh,
        };
        if (!server.IsSsh)
        {
            // The right-hand column, where shortcuts usually go.
            var host = server.Host ?? "Local";
            item.KeyboardAcceleratorTextOverride = server.Pid is int pid ? $"{host}  (pid {pid})" : host;
        }
        var tip = server.Identity?.Details().ToList() ?? [];
        tip.Add(server.Address);
        ToolTipService.SetToolTip(item, string.Join("\n", tip));
        var address = server.Address;
        item.Click += (_, _) =>
        {
            if (!isChecked) pick(address);
        };
        return item;
    }
}
