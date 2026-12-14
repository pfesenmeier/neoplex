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
/// One window: a sidebar of servers on the left (docs/design/sidebar.md),
/// each an <see cref="EditorView"/> on its own nvim session, over Mica. + in
/// the title bar opens a menu to start a server or connect to one; a row's X
/// detaches.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly AppArguments _args;
    private readonly Clipboard _clipboard;
    /// <summary>
    /// The selected server's background, for the editing surface. It is the
    /// tab strip's selected-tab brush, so the current tabpage joins the surface.
    /// </summary>
    private readonly SolidColorBrush _surfaceBrush;
    /// <summary>The window is the foreground window.</summary>
    private bool _active = true;
    /// <summary>Set when the window should close without asking any server again.</summary>
    private bool _closeAnyway;

    /// <summary>The window's servers, in the order they were opened. The sidebar groups them by repo.</summary>
    private readonly List<EditorView> _views = [];
    private EditorView? _selected;
    /// <summary>Each server's row in the sidebar.</summary>
    private readonly Dictionary<EditorView, ListViewItem> _rows = [];
    /// <summary>Group header rows, by their text, reused between rebuilds.</summary>
    private readonly Dictionary<string, ListViewItem> _headers = [];
    /// <summary>Set while the window changes the list itself, so its selection events are ignored.</summary>
    private bool _syncing;
    private bool _sidebarOpen = true;
    private bool _chromeHidden;

    public MainWindow(AppArguments args)
    {
        _args = args;
        InitializeComponent();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _clipboard = new Clipboard(hwnd);

        var scale = Win32.GetDpiForWindow(hwnd) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(1240 * scale), (int)(720 * scale)));

        // Our own title bar; Windows keeps its caption buttons, so snap layouts still work.
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragRegion);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        TitleArea.SizeChanged += (_, _) => FitCaptionInset();

        _surfaceBrush = (SolidColorBrush)Tabpages.Resources["TabViewItemHeaderBackgroundSelected"];
        Surface.Background = _surfaceBrush;
        SetUpTabpages();

        AddButton.Click += (_, _) => ShowNewTabMenu();
        SidebarButton.Click += (_, _) => ToggleSidebar();
        Servers.SelectionChanged += (_, _) => OnListSelectionChanged();
        // A click or Enter on a row hands the keyboard back to nvim; arrow keys stay in the list.
        Servers.ItemClick += (_, e) =>
        {
            var view = e.ClickedItem switch
            {
                ListViewItem { Tag: EditorView v } => v,
                SidebarRow row => row.View,
                _ => null,
            };
            if (view is not null) DispatcherQueue.TryEnqueue(() => view.FocusInput());
        };

        Activated += (_, e) =>
        {
            _active = e.WindowActivationState != WindowActivationState.Deactivated;
            _selected?.SetActive(_active);
        };
        AppWindow.Closing += (_, e) =>
        {
            // The close button asks each server the way its X would; the
            // window closes once the last one has gone.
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

    // MARK: Servers

    private IEnumerable<EditorView> Views => _views;

    private EditorView? Selected => _selected;

    /// <summary>Starts or attaches to a server: selected and last (or at <paramref name="at"/>), unless placed in the background.</summary>
    /// <param name="background">Where to put a server that isn't selected, and the grid size to start it at.</param>
    private void AddTab(AppArguments args, (int Index, (int Cols, int Rows) Size)? background = null, int? at = null)
    {
        var view = new EditorView(args, _clipboard) { Visibility = Visibility.Collapsed, InitialSize = background?.Size };
        view.Changed += OnViewChanged;
        view.TablineChanged += OnTablineChanged;
        view.Ended += RemoveTab;
        view.MovedAway += OnMovedAway;
        view.CommandRequested += (_, command) => Run(command);
        Editors.Children.Add(view);

        var row = new SidebarRow(view, CloseTab);
        var item = new ListViewItem { Tag = view, Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        item.ContextRequested += (_, e) => OnTabContextRequested(view, item, e);
        item.PointerEntered += (_, _) => row.SetHovered(true);
        item.PointerExited += (_, _) => row.SetHovered(false);
        _rows[view] = item;

        if (background is { } placed)
        {
            _views.Insert(Math.Clamp(placed.Index, 0, _views.Count), view);
            RefreshLabels();
            return;
        }
        if (at is int index && index >= 0 && index < _views.Count) _views.Insert(index, view);
        else _views.Add(view);
        RefreshLabels();
        Select(view);
    }

    /// <summary>Shows <paramref name="view"/>'s server and gives it the keyboard.</summary>
    private void Select(EditorView view)
    {
        _selected = view;
        ShowSelected();
        view.FocusInput();
    }

    /// <summary>The sidebar's selection moved, by click or arrow key: show that server.</summary>
    private void OnListSelectionChanged()
    {
        if (_syncing) return;
        if (Servers.SelectedItem is ListViewItem { Tag: EditorView view } && view != _selected)
        {
            _selected = view;
            ShowSelected();
        }
        else if (Servers.SelectedItem is null && _selected is not null)
        {
            // Keep a row selected while the window has a server.
            SyncSelection();
        }
    }

    private void ShowSelected()
    {
        if (_selected is not { } selected) return;
        foreach (var view in _views)
        {
            bool isSelected = view == selected;
            view.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
            view.SetActive(isSelected && _active);
        }
        SyncSelection();
        ApplyLook(selected);
        ShowTabpages(selected);
    }

    private void SyncSelection()
    {
        foreach (var (view, item) in _rows) ((SidebarRow)item.Content).SetSelected(view == _selected);
        if (_selected is null || !_rows.TryGetValue(_selected, out var row) || ReferenceEquals(Servers.SelectedItem, row)) return;
        _syncing = true;
        try { Servers.SelectedItem = row; }
        finally { _syncing = false; }
    }

    /// <summary>What each server is called in the title and dialogs, with any ref or pid added to tell two apart.</summary>
    private readonly Dictionary<EditorView, string> _labels = [];

    private string LabelOf(EditorView view) => _labels.TryGetValue(view, out var label) ? label : view.Label;

    /// <summary>
    /// Relabels every server: <c>repo · worktree</c>, the host first when it
    /// isn't local, and a ref or pid when two would read the same. Then
    /// rebuilds the sidebar's groups.
    /// </summary>
    private void RefreshLabels()
    {
        var names = TabLabels.Names(_views
            .Select(v => v.IsStarting
                ? new TabLabels.Tab(null, v.Label)
                : new TabLabels.Tab(v.RemoteHost, v.ServerName, v.Identity?.Ref, v.Pid))
            .ToList());
        _labels.Clear();
        for (int i = 0; i < _views.Count; i++)
        {
            var view = _views[i];
            _labels[view] = TabLabels.Label(view.IsStarting ? null : view.RemoteHost, names[i]);
            if (_rows.TryGetValue(view, out var item)) ToolTipService.SetToolTip(item, view.ToolTip);
        }
        RebuildSidebar();
    }

    /// <summary>
    /// Puts the rows in their groups (<see cref="SidebarGroups"/>), each group
    /// under a header. The list is only rebuilt when its order changes, so the
    /// selection and scroll position survive a relabel.
    /// </summary>
    private void RebuildSidebar()
    {
        var groups = SidebarGroups.Build(_views
            .Select(v => v.IsStarting
                ? new SidebarGroups.Server(null, v.Label)
                : new SidebarGroups.Server(v.RemoteHost, v.ServerName, v.Identity, v.Pid))
            .ToList());
        var wanted = new List<ListViewItem>();
        foreach (var group in groups)
        {
            wanted.Add(HeaderRow(group.Header, first: wanted.Count == 0));
            foreach (var row in group.Rows)
            {
                var item = _rows[_views[row.Index]];
                ((SidebarRow)item.Content).Set(row.Name, row.Ref);
                wanted.Add(item);
            }
        }
        if (Servers.Items.Cast<object>().SequenceEqual(wanted)) return;
        _syncing = true;
        try
        {
            Servers.Items.Clear();
            foreach (var item in wanted) Servers.Items.Add(item);
        }
        finally
        {
            _syncing = false;
        }
        SyncSelection();
    }

    /// <summary>A group's header: a disabled row, so it can't be selected or focused.</summary>
    private ListViewItem HeaderRow(string text, bool first)
    {
        if (!_headers.TryGetValue(text, out var header))
        {
            var label = new TextBlock
            {
                Text = text,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            label.SetValue(TextBlock.ForegroundProperty, Application.Current.Resources["TextFillColorSecondaryBrush"]);
            header = new ListViewItem { Content = label, IsEnabled = false, IsTabStop = false, MinHeight = 28 };
            _headers[text] = header;
        }
        header.Padding = new Thickness(header.Padding.Left, first ? 0 : 12, header.Padding.Right, 2);
        return header;
    }

    private static bool SameServer(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// :connect moved a row from server A to server B. Each row is a server,
    /// so A gets a row of its own again. If B already had a row, the moved
    /// row takes its place and the old one goes; otherwise A goes right
    /// after the moved row.
    /// </summary>
    private void OnMovedAway(EditorView view, string oldAddress, bool owned)
    {
        int index = _views.IndexOf(view);
        if (index < 0) return;
        foreach (var duplicate in Views.Where(v => v != view && SameServer(v.Address, view.Address)).ToList())
        {
            if (duplicate.OwnsServer) view.TakeOwnership();
            if (_views.Contains(duplicate))
            {
                // Put the moved server in the duplicate's slot; the duplicate's view goes once it has detached.
                _views.Remove(view);
                _views[_views.IndexOf(duplicate)] = view;
                RefreshLabels();
                Select(view);
            }
            duplicate.Detach();
        }
        if (Views.Any(v => v != view && SameServer(v.Address, oldAddress))) return;
        Log.Write($"reopening {oldAddress} in its own row");
        AddTab(_args with { Server = oldAddress, Container = null, Files = [], OwnsServer = owned, QuietIfGone = true },
            (Math.Min(index, _views.Count), view.CurrentGridSize));
    }

    private void OnViewChanged(EditorView view)
    {
        // A new name can make another server's label unique, or the same as this one.
        RefreshLabels();
        if (_selected is { } selected) ApplyLook(selected);
    }

    /// <summary>
    /// The window follows the selected server: its title, the surface in
    /// nvim's background, and light or dark chrome from how light that
    /// background is (docs/windows.md, Theme).
    /// </summary>
    private void ApplyLook(EditorView view)
    {
        // nvim's titlestring when the user has set 'title'.
        Title = view.Title.Length > 0 ? view.Title : $"{LabelOf(view)} — Neoplex";
        TitleText.Text = Title;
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
        DragRegion.Margin = new Thickness(0, 0, AppWindow.TitleBar.RightInset / scale, 0);
    }

    private void RemoveTab(EditorView view)
    {
        int index = _views.IndexOf(view);
        if (index >= 0) _views.RemoveAt(index);
        _rows.Remove(view);
        Editors.Children.Remove(view);
        view.Dispose();
        if (_selected == view)
        {
            _selected = null;
            if (_views.Count > 0) Select(_views[Math.Clamp(index, 0, _views.Count - 1)]);
        }
        RefreshLabels();
        if (_views.Count == 0)
        {
            _closeAnyway = true;
            Close();
        }
    }

    private bool _askingToClose;

    /// <summary>
    /// X on a row: detach from a server the window didn't start; for one it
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
                RequestedTheme = Root.RequestedTheme,
                Title = $"Close {LabelOf(view)}?",
                Content = "This window started this nvim. Detach leaves it running, to reconnect from + later. "
                    + "Quit stops it, asking first about unsaved changes.",
                PrimaryButtonText = "Detach",
                SecondaryButtonText = "Quit",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            };
            var answer = await dialog.ShowAsync();
            if (answer == ContentDialogResult.Primary) view.Detach();
            else if (answer == ContentDialogResult.Secondary) view.Quit();
            else _selected?.FocusInput();
        }
        finally
        {
            _askingToClose = false;
        }
    }

    /// <summary>
    /// The close button and Alt+F4: quit every server the window started
    /// (nvim prompts about unsaved changes) and detach from any other. The
    /// window closes when the last one has gone; a prompt answered "cancel"
    /// keeps it open.
    /// </summary>
    private void RequestCloseAll()
    {
        foreach (var view in Views.ToList())
        {
            if (view.IsLive && view.OwnsServer) view.Quit();
            else view.Detach();
        }
        // Show a server that may be asking about unsaved changes.
        if (Views.FirstOrDefault(v => v.IsLive && v.OwnsServer) is { } asking) Select(asking);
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
        if (Views.FirstOrDefault(v => SameServer(v.Address, address)) is { } open)
        {
            Select(open);
            return;
        }
        Log.Write("new server: connect " + address);
        AddTab(_args with { Server = address, Container = null, Folder = null, Files = [] });
    }

    /// <summary>Starts a server at <paramref name="spec"/>, last or right after <paramref name="after"/>, and keeps it in Recent.</summary>
    private void StartServer(RecentServers recent, ServerSpec spec, EditorView? after = null)
    {
        recent.Add(spec);
        Log.Write($"new server: start in {spec.Container ?? "Windows"} at {spec.Folder}");
        int? at = after is not null && _views.IndexOf(after) is var i and >= 0 ? i + 1 : null;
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

    private void ShowUnderAddButton(Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase flyout) => flyout.ShowAt(AddButton);

    // MARK: App shortcuts

    /// <summary>
    /// Hides the sidebar, our title bar and Windows' title bar, or brings
    /// them back. The border stays, so the window can still be resized and
    /// snapped.
    /// </summary>
    private void ToggleChrome()
    {
        _chromeHidden = !_chromeHidden;
        TitleArea.Visibility = _chromeHidden ? Visibility.Collapsed : Visibility.Visible;
        Surface.CornerRadius = _chromeHidden ? new CornerRadius(0) : new CornerRadius(8, 8, 0, 0);
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(true, !_chromeHidden);
        ApplySidebar();
        ApplyTabpagesVisibility();
        Selected?.FocusInput();
    }

    /// <summary>The sidebar button and Ctrl+Shift+S: hides the sidebar, or shows it, the title bar too if it was hidden.</summary>
    private void ToggleSidebar()
    {
        if (_chromeHidden)
        {
            _sidebarOpen = true;
            ToggleChrome();
            return;
        }
        _sidebarOpen = !_sidebarOpen;
        ApplySidebar();
        Selected?.FocusInput();
    }

    private void ApplySidebar() =>
        Sidebar.Visibility = _sidebarOpen && !_chromeHidden ? Visibility.Visible : Visibility.Collapsed;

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
            case AppCommand.ToggleSidebar:
                ToggleSidebar();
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
