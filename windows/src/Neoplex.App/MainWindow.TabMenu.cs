using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Neoplex.Core.Nvim;

namespace Neoplex.App;

/// <summary>
/// Right-click on a server tab (docs/design/server-identity-and-restore.md,
/// part 4): New worktree or workspace, the existing ones, a new server in the
/// same folder, the folder's path, and Detach or Quit.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>How long the menu waits for git or jj to list worktrees before opening without them.</summary>
    private static readonly TimeSpan ListLimit = TimeSpan.FromSeconds(3);

    private bool _tabMenuOpen;
    private bool _worktreeOpen;

    private void OnTabContextRequested(EditorView view, TabViewItem item, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        var position = e.TryGetPosition(item, out var p) ? p : (Windows.Foundation.Point?)null;
        ShowTabMenu(view, item, position);
    }

    private async void ShowTabMenu(EditorView view, TabViewItem item, Windows.Foundation.Point? position)
    {
        if (_tabMenuOpen || _worktreeOpen) return;
        _tabMenuOpen = true;
        try
        {
            var identity = view.IsLive ? view.Identity : null;
            var menu = new MenuFlyout();

            if (identity is { Repo: not null, Root: not null, Vcs: { } vcs } && view.CurrentClient is { } client)
            {
                string noun = Worktrees.Noun(vcs);
                var add = new MenuFlyoutItem { Text = $"New {noun}…", Icon = new FontIcon { Glyph = "" } }; // Add
                add.Click += (_, _) => ShowWorktreeForm(view, identity);
                menu.Items.Add(add);
                menu.Items.Add(await WorktreeListAsync(view, client, identity));
                menu.Items.Add(new MenuFlyoutSeparator());
            }

            if (identity is not null)
            {
                var here = new MenuFlyoutItem { Text = "New server in this folder", Icon = new FontIcon { Glyph = "" } }; // CommandPrompt
                here.Click += (_, _) => StartServer(RecentServers.Load(), new ServerSpec(view.RemoteHost, NativeFolder(identity.Cwd)));
                menu.Items.Add(here);

                var folder = identity.Root ?? identity.Cwd;
                var copy = new MenuFlyoutItem { Text = "Copy path", Icon = new FontIcon { Glyph = "" } }; // Copy
                copy.Click += (_, _) => CopyText(NativeFolder(folder));
                menu.Items.Add(copy);
                if (view.RemoteHost is null && Worktrees.IsWindowsPath(folder))
                {
                    var explorer = new MenuFlyoutItem { Text = "Open in Explorer", Icon = new FontIcon { Glyph = "" } }; // FolderOpen
                    explorer.Click += (_, _) => OpenInExplorer(NativeFolder(folder));
                    menu.Items.Add(explorer);
                }
                menu.Items.Add(new MenuFlyoutSeparator());
            }

            var detach = new MenuFlyoutItem { Text = view.IsLive ? "Detach" : "Close tab", Icon = new FontIcon { Glyph = "" } }; // ChromeClose
            detach.Click += (_, _) => view.Detach();
            menu.Items.Add(detach);
            if (view.IsLive && view.OwnsServer)
            {
                var quit = new MenuFlyoutItem { Text = "Quit server" };
                quit.Click += (_, _) => view.Quit();
                menu.Items.Add(quit);
            }

            menu.Closed += (_, _) => { if (!_worktreeOpen) Selected?.FocusInput(); };
            if (position is { } at) menu.ShowAt(item, new FlyoutShowOptions { Position = at });
            else menu.ShowAt(item);
        }
        catch (Exception e)
        {
            Log.Write("tab menu failed: " + e.Message);
        }
        finally
        {
            _tabMenuOpen = false;
        }
    }

    /// <summary>
    /// Worktrees ▸ or Workspaces ▸: each one, checked when a server is
    /// working in it. Picking one selects its tab, connects to its server,
    /// or starts a server there, at the same destination as this tab.
    /// </summary>
    private async Task<MenuFlyoutItemBase> WorktreeListAsync(EditorView view, NvimClient client, ServerIdentity identity)
    {
        var vcs = identity.Vcs!;
        var sub = new MenuFlyoutSubItem { Text = vcs == "jj" ? "Workspaces" : "Worktrees", Icon = new FontIcon { Glyph = "" } }; // Folder
        try
        {
            using var limit = new CancellationTokenSource(ListLimit);
            var listing = client.RunAsync(Worktrees.ListCommand(vcs), identity.Root!, limit.Token);
            var discovery = ServerDiscovery.ListAsync(client);
            var result = await listing;
            if (!result.Succeeded)
            {
                sub.Items.Add(new MenuFlyoutItem { Text = FirstLine(result.Error), IsEnabled = false });
                return sub;
            }
            List<KnownServer> servers;
            try { servers = await discovery.WaitAsync(ListLimit); }
            catch (Exception) { servers = []; }

            foreach (var tree in Worktrees.Parse(vcs, result.Stdout))
            {
                var open = Views.FirstOrDefault(v => v.IsLive && v.RemoteHost == view.RemoteHost && v.Identity?.Root is { } r && ServerIdentity.SamePath(r, tree.Path));
                var running = servers.FirstOrDefault(s => s.Identity?.Root is { } r && ServerIdentity.SamePath(r, tree.Path)
                    && (s.Host is null || s.Host == view.RemoteHost));
                var entry = new ToggleMenuFlyoutItem
                {
                    Text = tree.IsMain && vcs == "git" ? $"{tree.Name} (main)" : tree.Name,
                    IsChecked = open is not null || running is not null,
                    KeyboardAcceleratorTextOverride = tree.Ref ?? "",
                };
                ToolTipService.SetToolTip(entry, tree.Path);
                var path = tree.Path;
                entry.Click += (_, _) =>
                {
                    if (open is not null && ItemFor(open) is { } openItem) Tabs.SelectedItem = openItem;
                    else if (running is not null) Connect(running.Address);
                    else StartServer(RecentServers.Load(), new ServerSpec(view.RemoteHost, NativeFolder(path)));
                };
                sub.Items.Add(entry);
            }
            if (sub.Items.Count == 0) sub.Items.Add(new MenuFlyoutItem { Text = "None", IsEnabled = false });
        }
        catch (Exception e)
        {
            Log.Write($"listing {Worktrees.Noun(vcs)}s failed: {e.Message}");
            sub.Items.Add(new MenuFlyoutItem { Text = e is OperationCanceledException or TimeoutException ? $"{vcs} took too long" : FirstLine(e.Message), IsEnabled = false });
        }
        return sub;
    }

    /// <summary>
    /// New worktree… or New workspace…: the form, then the command through
    /// this tab's server. On success a server starts in the new folder in a
    /// new tab; on failure the dialog stays open with git's or jj's message.
    /// </summary>
    private async void ShowWorktreeForm(EditorView view, ServerIdentity identity)
    {
        if (_worktreeOpen || view.CurrentClient is not { } client) return;
        _worktreeOpen = true;
        try
        {
            var vcs = identity.Vcs!;
            IEnumerable<string> branches = [];
            if (vcs == "git")
            {
                try
                {
                    using var limit = new CancellationTokenSource(ListLimit);
                    var listed = await client.RunAsync(Worktrees.BranchesCommand, identity.Root!, limit.Token);
                    if (listed.Succeeded) branches = listed.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                }
                catch (Exception e)
                {
                    Log.Write("listing branches failed: " + e.Message);
                }
            }

            var form = new WorktreeForm(identity, branches);
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                RequestedTheme = Root.RequestedTheme,
                Title = $"New {Worktrees.Noun(vcs)}",
                Content = form,
                PrimaryButtonText = "Create",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            };
            string? created = null;
            bool running = false;

            async Task<bool> CreateAsync()
            {
                if (running) return false;
                if (form.Command is not { } command)
                {
                    form.ShowError(form.EnteredName.Length == 0 ? "Enter a name." : "Enter a folder.");
                    return false;
                }
                running = true;
                form.SetBusy(true);
                dialog.IsPrimaryButtonEnabled = false;
                try
                {
                    Log.Write("worktree: " + Worktrees.Display(command));
                    var result = await client.RunAsync(command, identity.Root!);
                    if (!result.Succeeded)
                    {
                        form.ShowError(result.Error);
                        return false;
                    }
                    created = form.Location;
                    return true;
                }
                catch (Exception e)
                {
                    form.ShowError(e.Message);
                    return false;
                }
                finally
                {
                    running = false;
                    form.SetBusy(false);
                    dialog.IsPrimaryButtonEnabled = true;
                }
            }

            dialog.PrimaryButtonClick += async (_, e) =>
            {
                var deferral = e.GetDeferral();
                e.Cancel = !await CreateAsync();
                deferral.Complete();
            };
            form.SubmitRequested += async () =>
            {
                if (await CreateAsync()) dialog.Hide();
            };
            await dialog.ShowAsync();
            if (created is { } folder)
                StartServer(RecentServers.Load(), new ServerSpec(view.RemoteHost, NativeFolder(folder)), after: view);
        }
        catch (Exception e)
        {
            Log.Write("worktree dialog failed: " + e.Message);
        }
        finally
        {
            _worktreeOpen = false;
            Selected?.FocusInput();
        }
    }

    /// <summary>A folder as the destination writes it: backslashes for Windows, as it is for a container.</summary>
    private static string NativeFolder(string path) =>
        Worktrees.IsWindowsPath(path) ? path.Replace('/', '\\') : path;

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? text;

    private static void CopyText(string text)
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }

    private static void OpenInExplorer(string folder)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { ArgumentList = { folder } });
        }
        catch (Exception e)
        {
            Log.Write("explorer failed: " + e.Message);
        }
    }
}
