using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Neoplex.Core.Input;
using Neoplex.Core.Model;
using Neoplex.Core.MsgPack;
using Neoplex.Core.Nvim;
using Windows.ApplicationModel.DataTransfer;

namespace Neoplex.App;

/// <summary>
/// One server tab: start or attach to one nvim session, draw each flushed
/// snapshot, pass keys, mouse and focus back, and follow nvim to a new
/// server on :restart and :connect (W4b). The window holds one per tab
/// (docs/windows.md, WQ22).
/// </summary>
public sealed partial class EditorView : UserControl, IDisposable
{
    private readonly AppArguments _args;
    private readonly Clipboard _clipboard;
    private readonly GridRenderer _renderer = new();
    private NvimSession? _session;

    /// <summary>Touched only under the session's lock (the model thread). Replaced on each new connection.</summary>
    private UiModel _model = new();
    /// <summary>The newest flushed snapshot. Touched only on the UI thread.</summary>
    private UiModel? _snapshot;

    /// <summary>True while a connection is up and attached. Touched only on the UI thread.</summary>
    private bool _attached;
    /// <summary>The session has ended or failed for good; closing the tab just removes it.</summary>
    private bool _exited;
    private bool _disposed;

    /// <summary>The connection keys, mouse and resizes go to, or null while moving between servers.</summary>
    private NvimClient? Client => _attached ? _session?.Current : null;
    private (int Cols, int Rows) _requestedSize;
    /// <summary>The window is active and this is its selected tab.</summary>
    private bool _focused;

    /// <summary>The label, title or background changed.</summary>
    public event Action<EditorView>? Changed;
    /// <summary>nvim's tabpages changed: one opened, closed, moved, renamed or became current.</summary>
    public event Action<EditorView>? TablineChanged;
    /// <summary>The server exited or was let go of; the tab should go.</summary>
    public event Action<EditorView>? Ended;
    /// <summary>An app shortcut the window handles (new tab, close tab, new window).</summary>
    public event Action<EditorView, AppCommand>? CommandRequested;
    /// <summary>
    /// :connect moved this tab to another server and left the old one
    /// running: its address, and whether this tab had started it.
    /// </summary>
    public event Action<EditorView, string, bool>? MovedAway;

    /// <summary>The server :connect is moving away from, until the new one attaches. UI thread only.</summary>
    private (string Address, bool Owned)? _leaving;

    /// <summary>The grid size to start at while the tab has never been shown (a background tab).</summary>
    internal (int Cols, int Rows)? InitialSize { get; init; }

    /// <summary>The grid size the tab's current area fits.</summary>
    internal (int Cols, int Rows) CurrentGridSize => GridSize();

    /// <summary>Counts the current server as one this tab started (it took over from a tab that did).</summary>
    public void TakeOwnership()
    {
        if (Address is { } address) _session?.Own(address);
    }

    internal EditorView(AppArguments args, Clipboard clipboard)
    {
        _args = args;
        _clipboard = clipboard;
        InitializeComponent();

        _blinkTimer = DispatcherQueue.CreateTimer();
        _blinkTimer.IsRepeating = false;
        _blinkTimer.Tick += (_, _) => BlinkTick();
        _resizeTimer = DispatcherQueue.CreateTimer();
        _resizeTimer.IsRepeating = false;
        _resizeTimer.Interval = ResizeInterval;
        _resizeTimer.Tick += (_, _) => SendSize();
        _detachTimer = DispatcherQueue.CreateTimer();
        _detachTimer.IsRepeating = false;
        _detachTimer.Interval = TimeSpan.FromSeconds(2);
        _detachTimer.Tick += (_, _) =>
        {
            // The server didn't answer :detach. Closing the pipe leaves it running all the same.
            Log.Write("no answer to :detach; closing the tab anyway");
            End();
        };

        InitPopupMenu();
        InitMessages();
        Canvas.Draw += OnDraw;
        Canvas.SizeChanged += (_, _) => OnCanvasSizeChanged();
        bool started = false;
        Canvas.Loaded += (_, _) =>
        {
            if (started) return;
            started = true;
            Canvas.XamlRoot.Changed += (_, _) => OnScaleChanged();
            Start();
        };
        Root.AllowDrop = true;
        Canvas.AllowDrop = true;
        Root.DragOver += OnDragOver;
        Root.Drop += OnDrop;
        Input.PreviewKeyDown += OnKeyDown;
        Input.TextChanged += (_, _) => { if (!_composing) SendTypedText(); };
        Input.TextCompositionStarted += (_, _) => SetComposing(true);
        Input.TextCompositionEnded += (_, _) =>
        {
            SetComposing(false);
            // The committed text may land after this event, so send it once the box has it.
            DispatcherQueue.TryEnqueue(SendTypedText);
        };
        Canvas.PointerPressed += OnPointerPressed;
        Canvas.PointerMoved += OnPointerMoved;
        Canvas.PointerReleased += OnPointerReleased;
        Canvas.PointerWheelChanged += OnPointerWheelChanged;
    }

    // MARK: What the window shows about this tab

    /// <summary>nvim's window title ('title' and 'titlestring'), or empty.</summary>
    public string Title => _snapshot?.Title ?? "";

    /// <summary>nvim's default background, for the surface and the selected tab.</summary>
    public Windows.UI.Color? BackgroundColor => _snapshot is { } s ? GridRenderer.ToColor(s.DefaultColors.Background) : null;

    /// <summary>The address of the current server, if it has one.</summary>
    public string? Address => _session?.Current?.Address ?? _args.Server;

    /// <summary>Whether the current server is one this tab started, so closing the tab may quit it.</summary>
    public bool OwnsServer => _session?.OwnsServer ?? false;

    /// <summary>Attached and not ended: closing needs nvim's say.</summary>
    public bool IsLive => _attached && !_exited && _session is not null;

    /// <summary>Where the server runs: a container's name, or Local.</summary>
    public string Host
    {
        get
        {
            var client = _session?.Current;
            if (client?.Settings.Container is { } container) return container;
            if (Address is { } a && NvimAddress.Parse(a) is NvimAddress.Wslc w) return w.Container;
            return _args.Server is null && _args.Container is { } c ? c : "Local";
        }
    }

    /// <summary>The host for a server that isn't on this machine, else null.</summary>
    public string? RemoteHost => Host == "Local" ? null : Host;

    /// <summary>Not attached yet, and not ended.</summary>
    public bool IsStarting => !_attached && !_exited;

    /// <summary>The server's cwd and repo, once attached.</summary>
    public ServerIdentity? Identity => _session?.Current?.Identity;

    /// <summary>The server's pid, once attached.</summary>
    public int? Pid => _session?.Current?.Info?.Pid;

    /// <summary>
    /// The tab's short name: the repo and worktree, or the cwd's folder (see
    /// <see cref="ServerIdentity.Name"/>). Without an identity, the address's name.
    /// </summary>
    public string ServerName
    {
        get
        {
            if (Identity is { } identity) return identity.Name;
            if (Address is not { } a) return Host;
            return NvimAddress.Parse(a) switch
            {
                NvimAddress.Wslc w => Path.GetFileName(w.Path.TrimEnd('/')),
                var parsed => parsed.Name,
            };
        }
    }

    /// <summary>The tab's label on its own; the window adds a ref or pid when two tabs would match.</summary>
    public string Label => IsStarting ? $"{Host} · starting…" : TabLabels.Label(RemoteHost, ServerName);

    /// <summary>Repo, worktree and ref; the root, and the cwd when it differs; then the host and the address.</summary>
    public string ToolTip
    {
        get
        {
            var lines = Identity?.Details().ToList() ?? [];
            lines.Add(Address is { } a ? $"{Host} · {a}" : Host);
            return string.Join("\n", lines);
        }
    }

    /// <summary>Called by the window: true while the window is active and this is the selected tab.</summary>
    public void SetActive(bool active)
    {
        if (_focused == active) return;
        _focused = active;
        _session?.SetFocus(active);
        if (active) Input.Focus(FocusState.Programmatic);
        RestartBlink();
        Canvas.Invalidate();
    }

    public void FocusInput() => Input.Focus(FocusState.Programmatic);

    // MARK: nvim

    private async void Start()
    {
        _renderer.Apply(CanvasDevice.GetSharedDevice(), GuiFont.Default, 0, GridScale);
        StyleInput();
        if (_focused) Input.Focus(FocusState.Programmatic);

        string? nvim = null;
        string? container = _args.Server is null ? _args.Container : null;
        if (container is not null)
        {
            // After a reboot the first wslc call boots the container session, and a stopped container needs starting.
            ShowStatus($"Starting {container}…");
        }
        else if (_args.Server is null)
        {
            nvim = NvimLocator.Find(_args.Nvim);
            if (nvim is null)
            {
                _exited = true;
                ShowStatus("Neoplex could not find nvim.exe.\n\nInstall Neovim (winget install Neovim.Neovim), put it on PATH, "
                    + "or start Neoplex with --nvim <path> or NEOPLEX_NVIM set.");
                Changed?.Invoke(this);
                return;
            }
        }
        else if (_args.Files.Count > 0)
        {
            // A running server gets the files with :drop once attached, like a drop.
            _pendingOpen.AddRange(_args.Files.Select(Path.GetFullPath));
        }

        // The bundled ConPTY goes first on nvim's PATH, so :terminal gets it. A conpty.dll
        // next to nvim.exe still wins, which is how a user picks their own.
        var conpty = Path.Combine(AppContext.BaseDirectory, "conpty");
        string[] pathPrefix = File.Exists(Path.Combine(conpty, "conpty.dll")) ? [conpty] : [];
        if (pathPrefix.Length == 0) Log.Write("no bundled ConPTY in " + conpty + "; :terminal uses the system one");

        // A tab that has never been shown has no area of its own yet.
        var (cols, rows) = Canvas.ActualWidth <= 0 && InitialSize is { } initial ? initial : GridSize();
        _session = new NvimSession(new NvimClient.Options
        {
            Executable = nvim,
            Server = _args.Server,
            // With --server, --container only says which container that server is in.
            Container = _args.Container,
            // A Windows path for nvim.exe, a container path in a container.
            WorkingDirectory = _args.Server is null ? _args.Folder : null,
            PathPrefix = pathPrefix,
            // As given: in a container they are container paths, and Windows ones are dropped with a message.
            Files = _args.Server is not null ? Array.Empty<string>() : _args.Files,
            Columns = cols,
            Rows = rows,
            AllowOlderNvim = _args.AllowOldNvim,
            RecordPath = _args.RecordPath,
            InstallClipboard = true,
            ExtTabline = true,
            ExtPopupmenu = true,
            ExtMessages = true,
            ExtMultigrid = true,
        }, OnSessionEvent)
        {
            RequestHandler = (method, args) => ClipboardProvider.Handle(_clipboard, method, args),
        };
        _requestedSize = (cols, rows);

        try
        {
            var version = await _session.StartAsync();
            if (_disposed) return;
            Log.Write($"attached to nvim {version} at {_args.Server ?? (container is not null ? "wslc://" + container : nvim)} ({_session.Current?.Address})");
            if (_args.OwnsServer && Address is { } owned) _session.Own(owned);
            OnAttached();
            _session.SetFocus(_focused);
        }
        catch (NvimClient.StartException e)
        {
            if (_args.QuietIfGone)
            {
                Log.Write($"{_args.Server} is gone: {e.Message}");
                End();
                return;
            }
            _exited = true;
            ShowStatus(e.Message);
            Changed?.Invoke(this);
        }
    }

    /// <summary>Every event from the session, in order, on the model thread.</summary>
    private void OnSessionEvent(NvimSession.Event e)
    {
        switch (e)
        {
            case NvimSession.Event.Redraw r:
                // A new server starts from an empty model; until its first flush the
                // tab keeps showing the old frame, so there is no blank flash.
                if (r.Fresh) _model = new UiModel();
                _model.Apply(r.Batch);
                var snapshot = _model.Snapshot();
                DispatcherQueue.TryEnqueue(() => Show(snapshot));
                break;
            case NvimSession.Event.Stderr s:
                Log.Write("nvim stderr: " + s.Line);
                break;
            case NvimSession.Event.Notification:
                break;
            case NvimSession.Event.IdentityChanged:
                DispatcherQueue.TryEnqueue(() => { if (!_disposed) Changed?.Invoke(this); });
                break;
            case NvimSession.Event.Moving m:
                Log.Write($"moving: {m.Move}");
                // Still on the old server here: note it, to reopen once the new one attaches.
                (string, bool)? leaving = m.Move is NvimSession.Move.Connect && _session?.Current?.Address is { } from
                    ? (from, _session.OwnsServer)
                    : null;
                DispatcherQueue.TryEnqueue(() =>
                {
                    _leaving = leaving;
                    _attached = false;
                    _mouseButton = null;
                    _holdFonts = true;
                    _detachTimer.Stop();
                });
                break;
            case NvimSession.Event.Attached a:
                Log.Write($"attached to {a.Address} (nvim {a.Version})");
                DispatcherQueue.TryEnqueue(() =>
                {
                    OnAttached();
                    if (_leaving is { } left && !string.Equals(left.Address, Address, StringComparison.OrdinalIgnoreCase))
                    {
                        _leaving = null;
                        MovedAway?.Invoke(this, left.Address, left.Owned);
                    }
                    _leaving = null;
                });
                break;
            case NvimSession.Event.AttachFailed f:
                Log.Write(f.ToString());
                DispatcherQueue.TryEnqueue(() =>
                {
                    // Go Back returns to the old server, so there is nothing to reopen.
                    _leaving = null;
                    ShowAttachFailed(f);
                });
                break;
            case NvimSession.Event.Ended end:
                Log.Write($"ended: {end.Disconnect}");
                DispatcherQueue.TryEnqueue(() =>
                {
                    _attached = false;
                    _exited = true;
                    _detachTimer.Stop();
                    if (end.Disconnect.IsClean) End();
                    else
                    {
                        ShowStatus(end.Disconnect is Disconnect.Lost
                            ? "Lost the connection to nvim: it stopped without exiting."
                            : $"{end.Disconnect}.");
                        Changed?.Invoke(this);
                    }
                });
                break;
        }
    }

    /// <summary>A connection is up: send what waited for it.</summary>
    private void OnAttached()
    {
        if (_disposed) return;
        _attached = true;
        _exited = false;
        Status.Visibility = Visibility.Collapsed;
        // The session attached at the size it last knew; the tab may have changed since.
        _requestedSize = (-1, -1);
        SendSize();
        if (_holdFonts && Client is { } attached) ReleaseFontsWhenReady(attached);
        if (_pendingOpen.Count > 0 && Client is { } client)
        {
            client.Open(_pendingOpen.ToArray());
            _pendingOpen.Clear();
        }
        Changed?.Invoke(this);
    }

    /// <summary>
    /// A :connect or :restart couldn't reach the new server. Offer the old
    /// one if it is still running, else closing the tab.
    /// </summary>
    private async void ShowAttachFailed(NvimSession.Event.AttachFailed failure)
    {
        _attached = false;
        ShowStatus(failure.ToString());
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Could not attach to nvim",
            Content = $"{failure.Address}: {failure.Message}",
            CloseButtonText = "Close Tab",
            DefaultButton = ContentDialogButton.Close,
        };
        if (failure.Previous is not null)
        {
            dialog.PrimaryButtonText = "Go Back";
            dialog.DefaultButton = ContentDialogButton.Primary;
        }
        var answer = await dialog.ShowAsync();
        if (answer == ContentDialogResult.Primary && failure.Previous is { } previous)
        {
            Status.Text = $"Attaching to {previous}…";
            _session?.Connect(previous);
        }
        else
        {
            End();
        }
    }

    private void Show(UiModel snapshot)
    {
        if (_disposed) return;
        var old = _snapshot;
        _snapshot = snapshot;
        // The blink starts over when the cursor moves or changes style, so it is
        // always visible right after typing.
        if (old is null || old.Cursor != snapshot.Cursor || old.CursorStyle != snapshot.CursorStyle) RestartBlink();
        ApplyFonts(snapshot);
        UpdateScrolls(old, snapshot);
        var background = GridRenderer.ToColor(snapshot.DefaultColors.Background);
        Root.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(background);
        Canvas.ClearColor = background;
        UpdateMessages(snapshot, old);
        PlaceInput(snapshot);
        if (old?.PopupMenu != snapshot.PopupMenu || (snapshot.PopupMenu is not null && old?.DefaultColors != snapshot.DefaultColors)) UpdatePopupMenu(snapshot);
        Canvas.Invalidate();
        if (old is null || old.Title != snapshot.Title || old.DefaultColors.Background != snapshot.DefaultColors.Background)
            Changed?.Invoke(this);
        if (old is null || !old.Tabline.SameTabs(snapshot.Tabline) || old.ShowTabline != snapshot.ShowTabline)
            TablineChanged?.Invoke(this);
    }

    // MARK: Tabpages (ext_tabline). Each action goes through nvim, so the strip only ever shows nvim's state.

    /// <summary>nvim's tabpages, as last flushed.</summary>
    public Tabline Tabline => _snapshot?.Tabline ?? Tabline.Empty;

    /// <summary>nvim's 'showtabline', which decides when the strip shows.</summary>
    public int ShowTabline => _snapshot?.ShowTabline ?? 1;

    public void SelectTabpage(NvimHandle tab) => Client?.Input(TablineCommands.Select(tab));

    public void CloseTabpage(NvimHandle tab) => Client?.Input(TablineCommands.Close(tab));

    public void NewTabpage() => Client?.Input(TablineCommands.New());

    public void MoveTabpage(NvimHandle tab, int from, int to)
    {
        if (TablineCommands.Move(tab, from, to) is { } command) Client?.Input(command);
    }

    /// <summary>
    /// True from a move until the new server's config has run. A new server
    /// starts with nvim's default guifont and only gets the user's from its
    /// config, so following it would re-measure the grid twice on every
    /// :restart. The old font stays meanwhile.
    /// </summary>
    private bool _holdFonts;

    /// <summary>
    /// Waits until the new server has finished starting (its config has run),
    /// then takes its guifont and linespace straight from it, so the font
    /// changes at most once. An embedded server holds requests while it reads
    /// its config, so this usually answers in one round trip.
    /// </summary>
    private async void ReleaseFontsWhenReady(NvimClient client)
    {
        try
        {
            var deadline = Environment.TickCount64 + 3000;
            while (Environment.TickCount64 < deadline)
            {
                var entered = await client.Rpc.RequestAsync("nvim_get_vvar", "vim_did_enter").WaitAsync(TimeSpan.FromSeconds(3));
                if (entered.IntValue == 1) break;
                await Task.Delay(50);
            }
            var font = await client.Rpc.RequestAsync("nvim_get_option_value", "guifont", MsgPackValue.EmptyMap);
            var linespace = await client.Rpc.RequestAsync("nvim_get_option_value", "linespace", MsgPackValue.EmptyMap);
            if (client != Client) return;
            _holdFonts = false;
            ApplyFonts(GuiFont.Parse(font.StringValue ?? ""), linespace.IntValue ?? 0);
        }
        catch (Exception e) when (e is Neoplex.Core.Rpc.RpcException or TimeoutException)
        {
            if (client != Client) return;
            _holdFonts = false;
            if (_snapshot is { } snapshot) ApplyFonts(snapshot);
        }
    }

    private void ApplyFonts(UiModel snapshot)
    {
        if (_holdFonts) return;
        ApplyFonts(snapshot.GuiFont, snapshot.Linespace);
    }

    /// <summary>
    /// Rebuilds the fonts when nvim's guifont or linespace changed, then asks
    /// nvim for the grid size the new cell fits. Names that match no installed
    /// font are reported in nvim, not swapped silently.
    /// </summary>
    private void ApplyFonts(GuiFont font, int linespace)
    {
        var wanted = (font, linespace);
        if (wanted == _renderer.Source) return;
        var missing = _renderer.Apply(CanvasDevice.GetSharedDevice(), font, linespace, GridScale);
        Log.Write($"fonts: {string.Join(", ", _renderer.Families)} at {font.Size ?? GridRenderer.DefaultSize}pt, linespace {linespace}, scale {GridScale}");
        if (missing.Count > 0 && Client is { } client)
        {
            var message = $"Neoplex: no installed font named {string.Join(", ", missing)} (guifont)";
            Log.Write(message);
            client.Echo(message);
        }
        StyleInput();
        SendSize();
    }

    private void ShowStatus(string message)
    {
        Log.Write(message);
        Status.Text = message;
        Status.Visibility = Visibility.Visible;
    }

    private (int Cols, int Rows) GridSize()
    {
        var m = _renderer.Metrics;
        int cols = Math.Max(1, (int)((Canvas.ActualWidth - 2 * GridRenderer.Padding) / m.CellWidth));
        int rows = Math.Max(1, (int)((Canvas.ActualHeight - 2 * GridRenderer.Padding) / m.CellHeight));
        return (cols, rows);
    }

    private void SendSize()
    {
        // While moving between servers the session keeps the size for the next attach.
        // A hidden tab has no size of its own; it gets the window's when shown again.
        if (_session is null || _exited || Visibility != Visibility.Visible || Canvas.ActualWidth <= 0) return;
        var size = GridSize();
        if (size == _requestedSize) return;
        _requestedSize = size;
        _lastResize = Environment.TickCount64;
        _session.TryResize(size.Cols, size.Rows);
    }

    // MARK: Resizing and scale

    /// <summary>How often a live resize asks nvim for a new grid size, as on the Mac.</summary>
    private static readonly TimeSpan ResizeInterval = TimeSpan.FromMilliseconds(50);
    private readonly DispatcherQueueTimer _resizeTimer;
    private long _lastResize;

    /// <summary>
    /// Asks nvim for the new size at most every 50ms during a live resize,
    /// and once more when it stops. Until nvim's grid_resize arrives the old
    /// grid is drawn anchored top-left, with nvim's background around it.
    /// </summary>
    private void OnCanvasSizeChanged()
    {
        if (_snapshot is { } snapshot) PlaceMessageOverlays(snapshot);
        if (Environment.TickCount64 - _lastResize >= ResizeInterval.TotalMilliseconds) SendSize();
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    /// <summary>Device pixels per DIP of the monitor the window is on.</summary>
    private float GridScale => (float)(Canvas.XamlRoot?.RasterizationScale ?? 1.0);

    /// <summary>
    /// The window moved to a monitor with another scale: snap the cell to the
    /// new pixel grid, which may change how many cells fit.
    /// </summary>
    private void OnScaleChanged()
    {
        if (_disposed || GridScale == _renderer.Scale) return;
        var (font, linespace) = _renderer.Source;
        _renderer.Apply(CanvasDevice.GetSharedDevice(), font, linespace, GridScale);
        Log.Write($"scale {GridScale}: cell {_renderer.Metrics.CellWidth}x{_renderer.Metrics.CellHeight}");
        StyleInput();
        if (_snapshot is { } snapshot) PlaceInput(snapshot);
        SendSize();
        Canvas.Invalidate();
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        // nvim's cursor is in the command line box while one is open, so the grid shows none.
        if (_snapshot is { } snapshot)
            _renderer.Draw(args.DrawingSession, snapshot, _focused || ShowsCmdline, _cursorOn && !ShowsCmdline, _scrolls);
    }

    // MARK: Smooth scrolling (M9b)

    /// <summary>Each window grid's scroll animation, by grid id. UI thread only.</summary>
    private readonly Dictionary<int, ScrollAnimation> _scrolls = [];
    /// <summary>Windows' Animation effects setting; off means scrolls jump, as Reduce Motion does on the Mac.</summary>
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private bool _animating;
    private TimeSpan _lastFrame;

    /// <summary>
    /// Starts an animation for each window nvim says scrolled since the last
    /// snapshot, from the rows the old snapshot showed. A window that changed
    /// size or went away stops animating.
    /// </summary>
    private void UpdateScrolls(UiModel? old, UiModel snapshot)
    {
        foreach (var grid in _scrolls.Keys.ToList())
        {
            if (!snapshot.Grids.TryGetValue(grid, out var now) || old?.Grids.GetValueOrDefault(grid) is not { } before
                || now.Width != before.Width || now.Height != before.Height || snapshot.ScrollRegion(grid) != old.ScrollRegion(grid))
                _scrolls.Remove(grid);
        }
        if (old is null) return;
        bool animate = _uiSettings.AnimationsEnabled;
        foreach (var (grid, delta) in snapshot.ScrollDeltas)
        {
            if (!old.Grids.TryGetValue(grid, out var before) || !snapshot.Grids.TryGetValue(grid, out var now)
                || now.Width != before.Width || now.Height != before.Height)
                continue;
            var (top, bottom) = old.ScrollRegion(grid);
            if (snapshot.ScrollRegion(grid) != (top, bottom)) continue;
            if (!_scrolls.TryGetValue(grid, out var scroll)) _scrolls[grid] = scroll = new ScrollAnimation();
            scroll.Scroll(delta, before.Rows.Skip(top).Take(bottom - top).ToList(), animate);
        }
        if (_scrolls.Values.Any(s => s.IsMoving)) StartAnimating();
    }

    /// <summary>Draws a frame on every vblank while any window is scrolling.</summary>
    private void StartAnimating()
    {
        if (_animating) return;
        _animating = true;
        _lastFrame = TimeSpan.Zero;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += OnRendering;
    }

    private void StopAnimating()
    {
        if (!_animating) return;
        _animating = false;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, object e)
    {
        var now = e is Microsoft.UI.Xaml.Media.RenderingEventArgs r ? r.RenderingTime : _lastFrame + TimeSpan.FromSeconds(1 / 60.0);
        double seconds = _lastFrame == TimeSpan.Zero ? 1 / 60.0 : (now - _lastFrame).TotalSeconds;
        _lastFrame = now;
        bool moving = false;
        foreach (var scroll in _scrolls.Values) moving |= scroll.Step(seconds);
        Canvas.Invalidate();
        if (!moving) StopAnimating();
    }

    // MARK: Cursor blink

    private readonly DispatcherQueueTimer _blinkTimer;
    /// <summary>False while a blinking cursor is in its off phase.</summary>
    private bool _cursorOn = true;

    /// <summary>Shows the cursor and starts its blink over. Only the focused tab blinks.</summary>
    private void RestartBlink()
    {
        _blinkTimer.Stop();
        if (!_cursorOn)
        {
            _cursorOn = true;
            Canvas.Invalidate();
        }
        if (!_focused || _snapshot?.CursorStyle.Blink is not { } blink) return;
        _blinkTimer.Interval = TimeSpan.FromMilliseconds(blink.Wait);
        _blinkTimer.Start();
    }

    private void BlinkTick()
    {
        if (!_focused || _snapshot?.CursorStyle.Blink is not { } blink)
        {
            RestartBlink();
            return;
        }
        _cursorOn = !_cursorOn;
        Canvas.Invalidate();
        _blinkTimer.Interval = TimeSpan.FromMilliseconds(_cursorOn ? blink.On : blink.Off);
        _blinkTimer.Start();
    }

    // MARK: Drag and drop

    /// <summary>Files dropped before nvim attached. Opened once it has.</summary>
    private readonly List<string> _pendingOpen = [];

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Open";
    }

    /// <summary>Dropped files and folders are opened with :drop, like files from the command line.</summary>
    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        List<string> paths;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            // Items with no path (from a phone or a zip's virtual folder) can't be opened by nvim.
            paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
        }
        finally
        {
            deferral.Complete();
        }
        if (paths.Count == 0) return;
        Log.Write($"dropped {paths.Count} item(s)");
        if (Client is { } client) client.Open(paths);
        else _pendingOpen.AddRange(paths);
    }

    // MARK: Keyboard

    /// <summary>True while an IME composes in the input box. Keys then belong to the IME.</summary>
    private bool _composing;

    private const int VK_PROCESSKEY = 0xE5;

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        int vk = (int)e.Key;
        // The IME is using the key (VK_PROCESSKEY), or is mid-composition: Enter, Esc,
        // arrows and Backspace edit the composition, not nvim's buffer.
        if (_composing || vk == VK_PROCESSKEY || Win32.IsModifierKey(vk)) return;

        var press = Win32.DescribeKey(vk, e.KeyStatus.ScanCode);
        switch (KeyTranslator.Translate(press))
        {
            case KeyAction.Input input:
                // Dropped while moving between servers, as the Mac app does.
                NoteKeyForMessages(input.Keys);
                Client?.Input(input.Keys);
                e.Handled = true;
                break;
            case KeyAction.Text:
                // The input box types it, which handles dead keys, AltGr and the emoji panel.
                break;
            case KeyAction.AppShortcut shortcut:
                if (shortcut.Command != AppCommand.System) e.Handled = true;
                CommandRequested?.Invoke(this, shortcut.Command);
                break;
        }
    }

    /// <summary>Sends what the input box holds to nvim and empties it.</summary>
    private void SendTypedText()
    {
        var text = Input.Text;
        if (text.Length == 0) return;
        Input.Text = "";
        if (Client is not { } client) return;
        // Named keys and chords went through KeyDown; a control character here is a leftover.
        text = string.Concat(text.Where(c => c >= ' ' && c != '\x7f'));
        if (text.Length > 0)
        {
            NoteKeyForMessages(text);
            client.Input(KeyTranslator.Escape(text));
        }
    }

    private void SetComposing(bool composing)
    {
        _composing = composing;
        // Shown only while composing, over the cursor cell, on nvim's background.
        InputBorder.Opacity = composing ? 1 : 0;
        Log.Write(composing ? "ime: composition started" : "ime: composition ended");
    }

    /// <summary>Gives the input box the grid's font and colors, so a composition looks like part of the grid.</summary>
    private void StyleInput()
    {
        Input.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(string.Join(", ", _renderer.Families));
        Input.FontSize = (_renderer.Source.Font.Size ?? GridRenderer.DefaultSize) * 96 / 72;
        Input.Height = _renderer.Metrics.CellHeight;
        Input.MinHeight = _renderer.Metrics.CellHeight;
    }

    /// <summary>
    /// Keeps the input box on nvim's cursor, so the IME's composition and
    /// candidate window appear there (docs/windows.md, IME).
    /// </summary>
    private void PlaceInput(UiModel snapshot)
    {
        var m = _renderer.Metrics;
        var cursor = snapshot.ScreenCursor ?? (snapshot.Cursor.Row, snapshot.Cursor.Col);
        InputBorder.Margin = new Thickness(GridRenderer.Padding + cursor.Col * m.CellWidth, GridRenderer.Padding + cursor.Row * m.CellHeight, 0, 0);
        // While nvim's command line box is open, typing goes there, so an IME composes over it.
        if (CmdlineBorder.Visibility == Visibility.Visible)
        {
            var box = CmdlineBorder.Margin;
            InputBorder.Margin = new Thickness(box.Left + CmdlineBorder.Padding.Left, box.Top + CmdlineBorder.Padding.Top, 0, 0);
        }
        var colors = snapshot.DefaultColors;
        InputBorder.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(GridRenderer.ToColor(colors.Background));
        Input.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(GridRenderer.ToColor(colors.Foreground));
    }

    // MARK: Closing

    private DateTime _quitRequested;
    private readonly DispatcherQueueTimer _detachTimer;

    /// <summary>Asks nvim to quit, with a prompt for unsaved changes. The tab goes when nvim exits.</summary>
    public void Quit()
    {
        if (!IsLive)
        {
            End();
            return;
        }
        // The close button and Alt+F4 can both ask for one press; one prompt is enough.
        if (DateTime.UtcNow - _quitRequested < TimeSpan.FromMilliseconds(500)) return;
        _quitRequested = DateTime.UtcNow;
        Client?.Input(@"<C-\><C-N><Cmd>confirm qa<CR>");
    }

    /// <summary>Lets go of the server and leaves it running. The tab goes once it has.</summary>
    public void Detach()
    {
        if (!IsLive)
        {
            End();
            return;
        }
        Log.Write("detaching from " + _session!.Current?.Address);
        _session.Detach();
        _detachTimer.Start();
    }

    /// <summary>Removes the tab without asking nvim: a server it started is stopped, any other left running.</summary>
    private void End()
    {
        if (_disposed) return;
        _exited = true;
        Ended?.Invoke(this);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _blinkTimer.Stop();
        _resizeTimer.Stop();
        _detachTimer.Stop();
        StopAnimating();
        // Stops an embedded nvim that is still running; only closes the pipe to any other server.
        _session?.Dispose();
        _renderer.Dispose();
    }

    /// <summary>Opens files in this tab's nvim with :drop, or once it attaches.</summary>
    public void Open(IReadOnlyList<string> paths)
    {
        if (Client is { } client) client.Open(paths);
        else _pendingOpen.AddRange(paths);
    }

    /// <summary>The current connection, for the + popover's discovery.</summary>
    public NvimClient? CurrentClient => Client;

    // MARK: Mouse

    private string? _mouseButton;
    /// <summary>The grid a press landed on; the drag and release go to it too, so a selection can run past its edge.</summary>
    private int _mouseGrid;
    private (int Row, int Col) _mouseCell;
    private double _wheelX, _wheelY;

    /// <summary>The grid under the pointer (ext_multigrid) and the cell in that grid.</summary>
    private (int Grid, int Row, int Col) TargetAt(PointerRoutedEventArgs e)
    {
        var (row, col) = CellAt(e);
        return _snapshot?.GridAt(row, col) ?? (1, row, col);
    }

    /// <summary>The cell under the pointer in the given grid's own coordinates, which may be outside it.</summary>
    private (int Row, int Col) CellIn(int grid, PointerRoutedEventArgs e)
    {
        var (row, col) = CellAt(e);
        return _snapshot?.Origin(grid) is { } o ? (row - o.Row, col - o.Col) : (row, col);
    }

    private bool MouseActive => Client is not null && _snapshot is { MouseEnabled: true };

    private (int Row, int Col) CellAt(PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(Canvas).Position;
        var m = _renderer.Metrics;
        var grid = _snapshot?.Grids.GetValueOrDefault(1);
        int col = (int)Math.Floor((p.X - GridRenderer.Padding) / m.CellWidth);
        int row = (int)Math.Floor((p.Y - GridRenderer.Padding) / m.CellHeight);
        return (Math.Clamp(row, 0, Math.Max(0, (grid?.Height ?? 1) - 1)), Math.Clamp(col, 0, Math.Max(0, (grid?.Width ?? 1) - 1)));
    }

    private static string MouseModifiers(PointerRoutedEventArgs e)
    {
        var mods = e.KeyModifiers;
        var s = "";
        if (mods.HasFlag(Windows.System.VirtualKeyModifiers.Control)) s += "C";
        if (mods.HasFlag(Windows.System.VirtualKeyModifiers.Menu)) s += "A";
        if (mods.HasFlag(Windows.System.VirtualKeyModifiers.Shift)) s += "S";
        return s;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Input.Focus(FocusState.Pointer);
        DismissPanel();
        if (!MouseActive) return;
        var props = e.GetCurrentPoint(Canvas).Properties;
        _mouseButton = props.IsLeftButtonPressed ? "left" : props.IsRightButtonPressed ? "right" : props.IsMiddleButtonPressed ? "middle" : null;
        if (_mouseButton is null) return;
        Canvas.CapturePointer(e.Pointer);
        var (grid, row, col) = TargetAt(e);
        _mouseGrid = grid;
        _mouseCell = (row, col);
        Client!.InputMouse(_mouseButton, "press", MouseModifiers(e), row, col, grid);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_mouseButton is null || !MouseActive) return;
        var cell = CellIn(_mouseGrid, e);
        if (cell == _mouseCell) return;
        _mouseCell = cell;
        Client!.InputMouse(_mouseButton, "drag", MouseModifiers(e), cell.Row, cell.Col, _mouseGrid);
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_mouseButton is null) return;
        Canvas.ReleasePointerCapture(e.Pointer);
        if (MouseActive)
        {
            var cell = CellIn(_mouseGrid, e);
            Client!.InputMouse(_mouseButton, "release", MouseModifiers(e), cell.Row, cell.Col, _mouseGrid);
        }
        _mouseButton = null;
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!MouseActive) return;
        var props = e.GetCurrentPoint(Canvas).Properties;
        var (grid, row, col) = TargetAt(e);
        // 120 is one notch; precision touchpads send smaller steps, which add up.
        const double notch = 120;
        if (props.IsHorizontalMouseWheel)
        {
            _wheelX += props.MouseWheelDelta;
            for (; _wheelX >= notch; _wheelX -= notch) Client!.InputMouse("wheel", "right", MouseModifiers(e), row, col, grid);
            for (; _wheelX <= -notch; _wheelX += notch) Client!.InputMouse("wheel", "left", MouseModifiers(e), row, col, grid);
        }
        else
        {
            _wheelY += props.MouseWheelDelta;
            for (; _wheelY >= notch; _wheelY -= notch) Client!.InputMouse("wheel", "up", MouseModifiers(e), row, col, grid);
            for (; _wheelY <= -notch; _wheelY += notch) Client!.InputMouse("wheel", "down", MouseModifiers(e), row, col, grid);
        }
        e.Handled = true;
    }
}
