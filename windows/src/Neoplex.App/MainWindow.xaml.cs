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
/// One window over Mica, showing one of its servers (docs/windows.md, WQ22),
/// each an <see cref="EditorView"/> on its own nvim session. The title bar
/// holds the menu button, which lists the servers and starts or connects to
/// one; the shown server's name, which opens its menu; and its buffers as tabs.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly AppArguments _args;
    private readonly Clipboard _clipboard;
    /// <summary>
    /// The shown server's background, for the editing surface. It is also the
    /// selected buffer tab's brush, so the current buffer joins the surface.
    /// </summary>
    private readonly SolidColorBrush _surfaceBrush;
    /// <summary>The window is the foreground window.</summary>
    private bool _active = true;
    /// <summary>Set when the window should close without asking any server again.</summary>
    private bool _closeAnyway;

    private bool _chromeHidden;

    /// <summary>The shown server's name, the host first when it isn't local.</summary>
    private readonly TabHeader _serverHeader = new();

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
        Buffers.SizeChanged += (_, _) => FitCaptionInset();

        _surfaceBrush = (SolidColorBrush)Root.Resources["SurfaceBrush"];
        Surface.Background = _surfaceBrush;
        // The current buffer's tab takes nvim's background, so it joins the surface below.
        Buffers.Resources["TabViewItemHeaderBackgroundSelected"] = _surfaceBrush;
        ServerButton.Content = _serverHeader;
        SetUpBuffers();

        MenuButton.Click += (_, _) => TogglePicker();
        SetUpPicker();
        ServerButton.Click += (_, _) => { if (Selected is { } view) ShowTabMenu(view, ServerButton, null); };

        Activated += (_, e) =>
        {
            _active = e.WindowActivationState != WindowActivationState.Deactivated;
            Selected?.SetActive(_active);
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

    /// <summary>Every server the window is connected to, in the order the menu lists them.</summary>
    private readonly List<EditorView> _views = [];

    private IEnumerable<EditorView> Views => _views;

    /// <summary>The server shown in the window.</summary>
    private EditorView? Selected { get; set; }

    /// <summary>Starts or attaches to a server and shows it: last, or at <paramref name="at"/>, unless placed in the background.</summary>
    /// <param name="background">Where to put a server that isn't shown, and the grid size to start it at.</param>
    private void AddTab(AppArguments args, (int Index, (int Cols, int Rows) Size)? background = null, int? at = null)
    {
        var view = new EditorView(args, _clipboard) { Visibility = Visibility.Collapsed, InitialSize = background?.Size };
        view.Changed += OnViewChanged;
        view.TablineChanged += OnTablineChanged;
        view.Ended += RemoveTab;
        view.MovedAway += OnMovedAway;
        view.CommandRequested += (_, command) => Run(command);
        Editors.Children.Add(view);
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
        if (!_views.Contains(view)) return;
        Selected = view;
        foreach (var v in _views)
        {
            bool isSelected = v == view;
            v.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
            v.SetActive(isSelected && _active);
        }
        RefreshLabels();
        ApplyLook(view);
        ShowBuffers(view);
        view.FocusInput();
    }

    /// <summary>What each server is called in the title, the menu and dialogs, with any ref or pid added to tell two apart.</summary>
    private readonly Dictionary<EditorView, string> _labels = [];

    private string LabelOf(EditorView view) => _labels.TryGetValue(view, out var label) ? label : view.Label;

    /// <summary>
    /// Relabels every server: <c>repo · worktree</c>, the host first when it
    /// isn't local, and a ref or pid when two would read the same.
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
            string? host = view.IsStarting ? null : view.RemoteHost;
            _labels[view] = TabLabels.Label(host, names[i]);
            if (view == Selected)
            {
                _serverHeader.Set(host, names[i]);
                ToolTipService.SetToolTip(ServerButton, view.ToolTip);
            }
        }
    }

    private static bool SameServer(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// :connect moved a view from server A to server B. A stays connected,
    /// listed where the moved view was. If B was already connected, the moved
    /// view takes its place and the old one goes; otherwise the moved view
    /// sits after A.
    /// </summary>
    private void OnMovedAway(EditorView view, string oldAddress, bool owned)
    {
        int index = _views.IndexOf(view);
        if (index < 0) return;
        foreach (var duplicate in _views.Where(v => v != view && SameServer(v.Address, view.Address)).ToList())
        {
            if (duplicate.OwnsServer) view.TakeOwnership();
            // Put the moved view in the duplicate's slot; the duplicate's view goes once it has detached.
            _views.Remove(view);
            _views[_views.IndexOf(duplicate)] = view;
            Select(view);
            duplicate.Detach();
        }
        if (_views.Any(v => v != view && SameServer(v.Address, oldAddress))) return;
        Log.Write($"reopening {oldAddress} in the background");
        AddTab(_args with { Server = oldAddress, Container = null, Files = [], OwnsServer = owned, QuietIfGone = true },
            (Math.Min(index, _views.Count), view.CurrentGridSize));
    }

    private void OnViewChanged(EditorView view)
    {
        // A new name can make another server's label unique, or the same as this one.
        RefreshLabels();
        if (Selected is { } selected) ApplyLook(selected);
    }

    /// <summary>
    /// The window follows the shown server: its name in the title, the
    /// surface and selected buffer tab in nvim's background, and light or
    /// dark chrome from how light that background is (docs/windows.md, Theme).
    /// </summary>
    private void ApplyLook(EditorView view)
    {
        // nvim's titlestring, when the user has set 'title', follows the server's name.
        Title = view.Title.Length > 0 ? $"{LabelOf(view)} · {view.Title}" : $"{LabelOf(view)} — Neoplex";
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

    /// <summary>A server has gone: show the next one, or close the window after the last.</summary>
    private void RemoveTab(EditorView view)
    {
        int index = _views.IndexOf(view);
        if (index >= 0) _views.RemoveAt(index);
        Editors.Children.Remove(view);
        view.Dispose();
        if (_views.Count == 0)
        {
            _closeAnyway = true;
            Close();
            return;
        }
        RefreshLabels();
        if (Selected == view) Select(_views[Math.Min(Math.Max(index, 0), _views.Count - 1)]);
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

    // MARK: The server picker

    /// <summary>The Create… dialog is open.</summary>
    private bool _createOpen;
    /// <summary>Counts opens of the picker, so a slow server listing from an earlier open is dropped.</summary>
    private int _pickerOpens;

    private void SetUpPicker()
    {
        Picker.CloseRequested += () => PickerPane.IsPaneOpen = false;
        PickerPane.PaneOpened += (_, _) => Picker.FocusQuery();
        // Back to nvim, unless a row opened the Create… dialog.
        PickerPane.PaneClosed += (_, _) => { if (!_createOpen) Selected?.FocusInput(); };
    }

    /// <summary>The menu button and Ctrl+Shift+O: opens the picker, or closes it when it's open.</summary>
    private void TogglePicker()
    {
        if (PickerPane.IsPaneOpen)
        {
            PickerPane.IsPaneOpen = false;
            return;
        }
        if (_createOpen) return;
        ShowPicker();
    }

    /// <summary>
    /// The picker's rows: the window's servers, to show one; start nvim here
    /// or in the container; the Create… form; recent servers to start again;
    /// then running servers to connect to, which come in once they're found.
    /// A server already connected is shown instead of connected twice.
    /// </summary>
    private async void ShowPicker()
    {
        int open = ++_pickerOpens;
        var recent = RecentServers.Load();
        var fixedRows = PickerRows(recent);
        Picker.Reset(fixedRows, "Finding running servers…");
        PickerPane.IsPaneOpen = true;
        // Already open from before (PaneOpened doesn't fire again): take the keyboard anyway.
        Picker.FocusQuery();

        List<KnownServer> servers;
        try
        {
            servers = await ServerDiscovery.ListAsync(Selected?.CurrentClient);
        }
        catch (Exception e)
        {
            Log.Write("listing servers failed: " + e.Message);
            if (open == _pickerOpens) Picker.SetItems(fixedRows, "Couldn't list running servers");
            return;
        }
        if (open != _pickerOpens || !PickerPane.IsPaneOpen) return;
        var running = RunningRows(servers).ToList();
        Picker.SetItems([.. fixedRows, .. running], running.Count == 0 ? "No other running servers" : "");
    }

    private List<PickerItem> PickerRows(RecentServers recent)
    {
        var rows = new List<PickerItem>();
        foreach (var view in _views)
            rows.Add(new PickerItem(LabelOf(view), view == Selected ? "shown" : "open", () => Select(view), view.ToolTip));
        rows.Add(new PickerItem("New nvim", "Windows", () => AddTab(_args with { Server = null, Container = null, Folder = null, Files = [] })));
        if (Wslc.Executable is not null)
        {
            var container = _args.Container ?? Wslc.DefaultContainer;
            rows.Add(new PickerItem($"New nvim in {container}", "WSL", () => AddTab(_args with { Server = null, Container = container, Folder = null, Files = [] })));
        }
        rows.Add(new PickerItem("Create…", "pick a folder", () => ShowCreateForm(recent)));
        foreach (var spec in recent.Items.Take(10))
            rows.Add(new PickerItem(spec.Folder, "recent · " + (spec.Container ?? "Windows"), () => StartServer(recent, spec)));
        return rows;
    }

    /// <summary>
    /// Running servers this window isn't connected to, a repo's under its
    /// name. SSH hosts are left out: nvim.exe can't :connect ssh:// yet.
    /// </summary>
    private IEnumerable<PickerItem> RunningRows(List<KnownServer> servers)
    {
        foreach (var server in servers)
        {
            if (server.IsSsh || Views.Any(v => SameServer(v.Address, server.Address))) continue;
            var text = server.Identity is { Repo: { } repo } identity
                ? $"{repo} · {ServerMenu.InRepoText(identity)}"
                : server.Identity?.Name ?? server.Name;
            var host = server.Host ?? "local";
            var detail = server.Pid is int pid ? $"{host} · pid {pid}" : host;
            var tip = server.Identity?.Details().ToList() ?? [];
            tip.Add(server.Address);
            var address = server.Address;
            yield return new PickerItem(text, detail, () => Connect(address), string.Join("\n", tip));
        }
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
        int? at = after is not null && _views.IndexOf(after) is >= 0 and var i ? i + 1 : null;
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

    // MARK: App shortcuts

    /// <summary>
    /// Hides the title bar (servers and buffers) and Windows' title bar, or brings them back.
    /// The border stays, so the window can still be resized and snapped.
    /// </summary>
    private void ToggleChrome()
    {
        _chromeHidden = !_chromeHidden;
        TitleArea.Visibility = _chromeHidden ? Visibility.Collapsed : Visibility.Visible;
        Surface.CornerRadius = _chromeHidden ? new CornerRadius(0) : new CornerRadius(8, 8, 0, 0);
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(true, !_chromeHidden);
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
            case AppCommand.ShowServers:
                TogglePicker();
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
