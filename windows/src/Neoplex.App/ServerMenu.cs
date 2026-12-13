using Microsoft.UI.Xaml.Controls;
using Neoplex.Core.Nvim;

namespace Neoplex.App;

/// <summary>Known servers as menu items, for the + popover and the Ctrl+Shift+O switcher.</summary>
public static class ServerMenu
{
    /// <summary>
    /// Adds one item per server, most recently active first, SSH hosts after a
    /// separator. <paramref name="checkedAddress"/> is shown checked and does
    /// nothing when picked.
    /// </summary>
    public static void AddServers(IList<MenuFlyoutItemBase> items, IReadOnlyList<KnownServer> servers, string? checkedAddress, Action<string> pick)
    {
        bool anySsh = false;
        foreach (var server in servers)
        {
            if (server.IsSsh && !anySsh)
            {
                anySsh = true;
                items.Add(new MenuFlyoutSeparator());
            }
            bool isChecked = server.IsCurrent && checkedAddress is not null
                || checkedAddress is not null && server.Address.Equals(checkedAddress, StringComparison.OrdinalIgnoreCase);
            var item = new ToggleMenuFlyoutItem
            {
                Text = server.Pid is int pid ? $"{server.Name}  (pid {pid})" : server.Name,
                IsChecked = isChecked,
                // nvim.exe can't :connect ssh:// (Win32-OpenSSH has no ControlMaster); the Ssh host comes later.
                IsEnabled = !server.IsSsh,
            };
            ToolTipService.SetToolTip(item, server.Address);
            var address = server.Address;
            item.Click += (_, _) =>
            {
                if (!isChecked) pick(address);
            };
            items.Add(item);
        }
        if (servers.Count == 0)
            items.Add(new MenuFlyoutItem { Text = "No servers found", IsEnabled = false });
    }
}
