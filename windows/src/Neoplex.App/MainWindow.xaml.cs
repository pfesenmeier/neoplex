using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Neoplex.Core.Input;
using Neoplex.Core.Nvim;
using Windows.Graphics;

namespace Neoplex.App;

/// <summary>
/// One window: server tabs in the title bar (docs/windows.md, WQ22), each an
/// <see cref="EditorView"/> on its own nvim session, over Mica. + opens a
/// popover to start a server or connect to one in a new tab; X detaches.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly AppArguments _args;
    private readonly Clipboard _clipboard;
    /// <summary>The selected tab's background, shared by the surface and the selected tab header.</summary>
    private readonly SolidColorBrush _surfaceBrush;
    /// <summary>The window is the foreground window.</summary>
    private bool _active = true;
    /// <summary>Set when the window should close without asking any tab again.</summary>
    private bool _closeAnyway;

    public MainWindow(AppArguments args)
    {
        _args = args;
        InitializeComponent();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _clipboard = new Clipboard(hwnd);

        var scale = Win32.GetDpiForWindow(hwnd) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(1000 * scale), (int)(680 * scale)));

        // The tabs are the title bar; Windows keeps its own caption buttons, so snap layouts still work.
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragRegion);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        Tabs.SizeChanged += (_, _) => FitCaptionInset();

        _surfaceBrush = (SolidColorBrush)Tabs.Resources["TabViewItemHeaderBackgroundSelected"];
        Surface.Background = _surfaceBrush;

        Tabs.AddTabButtonClick += (_, _) => ShowNewTabMenu();
        Tabs.TabCloseRequested += (_, e) => { if (e.Tab.Tag is EditorView view) CloseTab(view); };
        Tabs.SelectionChanged += (_, _) => OnSelectionChanged();
        // A drag leaves focus on the tab; give it back to nvim. A tab dropped outside the window stays put.
        Tabs.TabDragCompleted += (_, _) => Selected?.FocusInput();

        Activated += (_, e) =>
        {
            _active = e.WindowActivationState != WindowActivationState.Deactivated;
            Selected?.SetActive(_active);
        };
        AppWindow.Closing += (_, e) =>
        {
            // The close button asks each tab's server the way its X would; the
            // window closes once the last tab has gone.
            if (!_closeAnyway && Views.Any(v => v.IsLive))
            {
                e.Cancel = true;
                RequestCloseAll();
            }
        };
        Closed += (_, _) =>
        {
            // Stops embedded servers that are still running; only closes the pipe to any other.
            foreach (var view in Views.ToList()) view.Dispose();
        };

        AddTab(args);
    }

    // MARK: Tabs

    private IEnumerable<EditorView> Views => Tabs.TabItems.OfType<TabViewItem>().Select(t => (EditorView)t.Tag);

    private EditorView? Selected => (Tabs.SelectedItem as TabViewItem)?.Tag as EditorView;

    private TabViewItem? ItemFor(EditorView view) => Tabs.TabItems.OfType<TabViewItem>().FirstOrDefault(t => ReferenceEquals(t.Tag, view));

    /// <summary>Starts or attaches to a server in a new tab: selected and last (or at <paramref name="at"/>), unless placed in the background.</summary>
    /// <param name="background">Where to put a tab that isn't selected, and the grid size to start it at.</param>
    private void AddTab(AppArguments args, (int Index, (int Cols, int Rows) Size)? background = null, int? at = null)
    {
        var view = new EditorView(args, _clipboard) { Visibility = Visibility.Collapsed, InitialSize = background?.Size };
        view.Changed += OnViewChanged;
        view.Ended += RemoveTab;
        view.MovedAway += OnMovedAway;
        view.CommandRequested += (_, command) => Run(command);
        Editors.Children.Add(view);
        var item = new TabViewItem
        {
            Tag = view,
            Header = new TabHeader(),
            IconSource = new FontIconSource { Glyph = "" }, // CommandPrompt
        };
        item.ContextRequested += (_, e) => OnTabContextRequested(view, item, e);
        if (background is { } placed)
        {
            var selected = Tabs.SelectedItem;
            Tabs.TabItems.Insert(placed.Index, item);
            if (!ReferenceEquals(Tabs.SelectedItem, selected)) Tabs.SelectedItem = selected;
        }
        else
        {
            if (at is int index && index < Tabs.TabItems.Count) Tabs.TabItems.Insert(index, item);
            else Tabs.TabItems.Add(item);
            Tabs.SelectedItem = item;
        }
        RefreshLabels();
    }

    /// <summary>What each tab shows now, with any ref or pid added to tell two apart.</summary>
    private readonly Dictionary<EditorView, string> _labels = [];

    private string LabelOf(EditorView view) => _labels.TryGetValue(view, out var label) ? label : view.Label;

    /// <summary>
    /// Relabels every tab: <c>repo · worktree</c>, the host first when it
    /// isn't local, and a ref or pid when two tabs would read the same.
    /// </summary>
    private void RefreshLabels()
    {
        var views = Views.ToList();
        var names = TabLabels.Names(views
            .Select(v => v.IsStarting
                ? new TabLabels.Tab(null, v.Label)
                : new TabLabels.Tab(v.RemoteHost, v.ServerName, v.Identity?.Ref, v.Pid))
            .ToList());
        _labels.Clear();
        for (int i = 0; i < views.Count; i++)
        {
            var view = views[i];
            string? host = view.IsStarting ? null : view.RemoteHost;
            _labels[view] = TabLabels.Label(host, names[i]);
            if (ItemFor(view) is not { } item) continue;
            if (item.Header is TabHeader header) header.Set(host, names[i]);
            ToolTipService.SetToolTip(item, view.ToolTip);
        }
    }

    private static bool SameServer(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// :connect moved a tab from server A to server B. Each tab is a server,
    /// so A gets a tab of its own again where the moved tab was. If B already
    /// had a tab, the moved tab takes that tab's place and the old one goes,
    /// so B stays where it was; otherwise the moved tab sits after A.
    /// </summary>
    private void OnMovedAway(EditorView view, string oldAddress, bool owned)
    {
        if (ItemFor(view) is not { } item) return;
        int index = Tabs.TabItems.IndexOf(item);
        foreach (var duplicate in Views.Where(v => v != view && SameServer(v.Address, view.Address)).ToList())
        {
            if (duplicate.OwnsServer) view.TakeOwnership();
            if (ItemFor(duplicate) is { } duplicateItem)
            {
                // Put the moved tab in the duplicate's slot; the duplicate's view goes once it has detached.
                Tabs.TabItems.Remove(item);
                Tabs.TabItems[Tabs.TabItems.IndexOf(duplicateItem)] = item;
                Tabs.SelectedItem = item;
            }
            duplicate.Detach();
        }
        if (Views.Any(v => v != view && SameServer(v.Address, oldAddress))) return;
        Log.Write($"reopening {oldAddress} in its own tab");
        AddTab(_args with { Server = oldAddress, Container = null, Files = [], OwnsServer = owned, QuietIfGone = true },
            (Math.Min(index, Tabs.TabItems.Count), view.CurrentGridSize));
    }

    private void OnSelectionChanged()
    {
        // A drag to reorder takes the tab out and puts it back, passing through no selection; keep the editor shown meanwhile.
        if (Selected is not { } selected) return;
        foreach (var view in Views)
        {
            bool isSelected = view == selected;
            view.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
            view.SetActive(isSelected && _active);
        }
        ApplyLook(selected);
        selected.FocusInput();
    }

    private void OnViewChanged(EditorView view)
    {
        // A new name can make another tab's label unique, or the same as this one.
        RefreshLabels();
        if (Selected is { } selected) ApplyLook(selected);
    }

    /// <summary>
    /// The window follows the selected tab: its title, the surface and
    /// selected tab in nvim's background, and light or dark chrome from how
    /// light that background is (docs/windows.md, Theme).
    /// </summary>
    private void ApplyLook(EditorView view)
    {
        // nvim's titlestring when the user has set 'title'.
        Title = view.Title.Length > 0 ? view.Title : $"{LabelOf(view)} — Neoplex";
        if (view.BackgroundColor is not { } background) return;
        _surfaceBrush.Color = background;
        double luminance = (0.2126 * background.R + 0.7152 * background.G + 0.0722 * background.B) / 255;
        var theme = luminance < 0.5 ? ElementTheme.Dark : ElementTheme.Light;
        if (Root.RequestedTheme == theme) return;
        Root.RequestedTheme = theme;
        var foreground = theme == ElementTheme.Dark ? Colors.White : Colors.Black;
        AppWindow.TitleBar.ButtonForegroundColor = foreground;
        AppWindow.TitleBar.ButtonHoverForegroundColor = foreground;
        AppWindow.TitleBar.ButtonHoverBackgroundColor = theme == ElementTheme.Dark
            ? Windows.UI.Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF)
            : Windows.UI.Color.FromArgb(0x0F, 0x00, 0x00, 0x00);
    }

    /// <summary>Keeps the drag region clear of Windows' caption buttons.</summary>
    private void FitCaptionInset()
    {
        var scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
        DragRegion.MinWidth = AppWindow.TitleBar.RightInset / scale + 48;
    }

    private void RemoveTab(EditorView view)
    {
        if (ItemFor(view) is { } item)
        {
            int index = Tabs.TabItems.IndexOf(item);
            Tabs.TabItems.Remove(item);
            if (Tabs.TabItems.Count > 0 && Selected is null)
                Tabs.SelectedIndex = Math.Min(index, Tabs.TabItems.Count - 1);
        }
        Editors.Children.Remove(view);
        view.Dispose();
        RefreshLabels();
        if (Tabs.TabItems.Count == 0)
        {
            _closeAnyway = true;
            Close();
        }
    }

    private bool _askingToClose;

    /// <summary>
    /// X on a tab: detach from a server the tab didn't start; for one it
    /// started, ask whether to leave it running or quit it (WQ22).
    /// </summary>
    private async void CloseTab(EditorView view)
    {
        if (!view.IsLive || !view.OwnsServer)
        {
            view.Detach();
            return;
        }
        if (_askingToClose) return;
        _askingToClose = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = $"Close {LabelOf(view)}?",
                Content = "This tab started this nvim. Detach leaves it running, to reconnect from + later. "
                    + "Quit stops it, asking first about unsaved changes.",
                PrimaryButtonText = "Detach",
                SecondaryButtonText = "Quit",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            };
            var answer = await dialog.ShowAsync();
            if (answer == ContentDialogResult.Primary) view.Detach();
            else if (answer == ContentDialogResult.Secondary) view.Quit();
            else view.FocusInput();
        }
        finally
        {
            _askingToClose = false;
        }
    }

    /// <summary>
    /// The close button and Alt+F4: every tab quits a server it started (nvim
    /// prompts about unsaved changes) and detaches from any other. The window
    /// closes when the last tab has gone; a prompt left answered "cancel"
    /// keeps it open.
    /// </summary>
    private void RequestCloseAll()
    {
        foreach (var view in Views.ToList())
        {
            if (view.IsLive && view.OwnsServer) view.Quit();
            else view.Detach();
        }
        // Show a tab that may be asking about unsaved changes.
        if (Views.FirstOrDefault(v => v.IsLive && v.OwnsServer) is { } asking && ItemFor(asking) is { } item)
            Tabs.SelectedItem = item;
    }

    // MARK: The + menu

    private bool _newTabMenuOpen;
    /// <summary>The Create… dialog is open.</summary>
    private bool _createOpen;

    /// <summary>
    /// +: a menu to start nvim here or in the container, open the Create…
    /// form, start a recent server again, or connect to a running server, in a
    /// new tab. A server already open in a tab is selected instead of opened twice.
    /// </summary>
    private async void ShowNewTabMenu()
    {
        if (_newTabMenuOpen || _createOpen) return;
        _newTabMenuOpen = true;
        try
        {
            var recent = RecentServers.Load();
            var menu = new MenuFlyout();
            menu.Items.Add(NewItem("New nvim", "\uE756", _args with { Server = null, Container = null, Folder = null, Files = [] })); // CommandPrompt
            if (Wslc.Executable is not null)
            {
                var container = _args.Container ?? Wslc.DefaultContainer;
                menu.Items.Add(NewItem($"New nvim in {container}", "\uE7F4", _args with { Server = null, Container = container, Folder = null, Files = [] })); // TVMonitor
            }
            var create = new MenuFlyoutItem { Text = "Create…", Icon = new FontIcon { Glyph = "\uE8F4" } }; // NewFolder
            create.Click += (_, _) => ShowCreateForm(recent);
            menu.Items.Add(create);

            if (recent.Items.Count > 0)
            {
                var sub = new MenuFlyoutSubItem { Text = "Recent", Icon = new FontIcon { Glyph = "\uE81C" } }; // History
                foreach (var spec in recent.Items.Take(10))
                {
                    var item = new MenuFlyoutItem
                    {
                        Text = FolderPath.Name(spec.Folder),
                        KeyboardAcceleratorTextOverride = spec.Container ?? "Windows",
                    };
                    ToolTipService.SetToolTip(item, $"{spec.Folder}\n{spec.Container ?? "Windows"}");
                    item.Click += (_, _) => StartServer(recent, spec);
                    sub.Items.Add(item);
                }
                menu.Items.Add(sub);
            }

            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(new MenuFlyoutItem { Text = "Connect", IsEnabled = false });
            var servers = await ServerDiscovery.ListAsync(Selected?.CurrentClient);
            ServerMenu.AddServers(menu.Items, servers, checkedAddress: null, Connect);
            menu.Closed += (_, _) => { if (!_createOpen) Selected?.FocusInput(); };
            ShowUnderAddButton(menu);
        }
        catch (Exception e)
        {
            Log.Write("new tab menu failed: " + e.Message);
        }
        finally
        {
            _newTabMenuOpen = false;
        }
    }

    private MenuFlyoutItem NewItem(string text, string glyph, AppArguments args)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        item.Click += (_, _) => AddTab(args);
        return item;
    }

    private void Connect(string address)
    {
        if (Views.FirstOrDefault(v => SameServer(v.Address, address)) is { } open && ItemFor(open) is { } item)
        {
            Tabs.SelectedItem = item;
            return;
        }
        Log.Write("new tab: connect " + address);
        AddTab(_args with { Server = address, Container = null, Folder = null, Files = [] });
    }

    /// <summary>Starts a server at <paramref name="spec"/> in a new tab, last or right after <paramref name="after"/>, and keeps it in Recent.</summary>
    private void StartServer(RecentServers recent, ServerSpec spec, EditorView? after = null)
    {
        recent.Add(spec);
        Log.Write($"new tab: start in {spec.Container ?? "Windows"} at {spec.Folder}");
        int? at = after is not null && ItemFor(after) is { } afterItem ? Tabs.TabItems.IndexOf(afterItem) + 1 : null;
        AddTab(_args with { Server = null, Container = spec.Container, Folder = spec.Folder, Files = [] }, at: at);
    }

    /// <summary>
    /// Create…: a dialog, centered over the dimmed window, to pick where nvim
    /// runs and in which folder (see <see cref="ServerPopover"/>). Start checks
    /// the folder first and keeps the dialog open with the reason if it's wrong.
    /// </summary>
    private async void ShowCreateForm(RecentServers recent)
    {
        if (_createOpen) return;
        _createOpen = true;
        try
        {
            var form = new ServerPopover(recent, AppWindow.Id, _args.Container);
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                // Follow the chrome's light or dark look, which comes from nvim's background.
                RequestedTheme = Root.RequestedTheme,
                Title = "New server",
                Content = form,
                PrimaryButtonText = "Start",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            };
            ServerSpec? chosen = null;
            dialog.PrimaryButtonClick += async (_, e) =>
            {
                var deferral = e.GetDeferral();
                chosen = await form.ResolveAsync();
                e.Cancel = chosen is null;
                deferral.Complete();
            };
            // Enter in the folder box starts too.
            form.SubmitRequested += async () =>
            {
                if (await form.ResolveAsync() is not { } spec) return;
                chosen = spec;
                dialog.Hide();
            };
            await dialog.ShowAsync();
            if (chosen is { } start) StartServer(recent, start);
        }
        catch (Exception e)
        {
            Log.Write("create dialog failed: " + e.Message);
        }
        finally
        {
            _createOpen = false;
            Selected?.FocusInput();
        }
    }

    private void ShowUnderAddButton(Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase flyout)
    {
        if (FindByName(Tabs, "AddButton") is { } add) flyout.ShowAt(add);
        else flyout.ShowAt(Tabs);
    }

    private static FrameworkElement? FindByName(DependencyObject parent, string name)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement { Name: var n } element && n == name) return element;
            if (FindByName(child, name) is { } found) return found;
        }
        return null;
    }

    // MARK: App shortcuts

    /// <summary>
    /// Hides the tabs and Windows' title bar, or brings them back. The border
    /// stays, so the window can still be resized and snapped.
    /// </summary>
    private void ToggleChrome()
    {
        bool hide = Tabs.Visibility == Visibility.Visible;
        Tabs.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
        Surface.CornerRadius = hide ? new CornerRadius(0) : new CornerRadius(8, 8, 0, 0);
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(true, !hide);
        Selected?.FocusInput();
    }

    private void Run(AppCommand command)
    {
        switch (command)
        {
            case AppCommand.NewWindow:
                new MainWindow(_args with { Files = [], Server = null }).Activate();
                break;
            case AppCommand.CloseWindow:
                if (Views.Any(v => v.IsLive)) RequestCloseAll();
                else
                {
                    _closeAnyway = true;
                    Close();
                }
                break;
            case AppCommand.ToggleChrome:
                ToggleChrome();
                break;
            case AppCommand.System:
                break;
            default:
                // Text size (W6) and settings (W8) come later.
                Log.Write($"app shortcut {command} does nothing yet");
                break;
        }
    }
}
