using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Neoplex.Core.Input;
using Neoplex.Core.Model;
using Neoplex.Core.MsgPack;
using Neoplex.Core.Nvim;
using Microsoft.UI.Dispatching;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;

namespace Neoplex.App;

/// <summary>
/// One window on one embedded nvim (W2): spawn, attach, draw each flushed
/// snapshot, and pass keys, mouse and focus back.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly AppArguments _args;
    private readonly GridRenderer _renderer = new();
    private NvimClient? _client;

    /// <summary>Touched only on the rpc reader thread (the model thread).</summary>
    private readonly UiModel _model = new();
    /// <summary>The newest flushed snapshot. Touched only on the UI thread.</summary>
    private UiModel? _snapshot;

    private bool _attached;
    private bool _exited;
    private (int Cols, int Rows) _requestedSize;
    private bool _focused = true;
    private readonly Clipboard _clipboard;

    public MainWindow(AppArguments args)
    {
        _args = args;
        InitializeComponent();
        _clipboard = new Clipboard(WinRT.Interop.WindowNative.GetWindowHandle(this));

        var scale = Win32.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(1000 * scale), (int)(680 * scale)));

        _blinkTimer = DispatcherQueue.CreateTimer();
        _blinkTimer.IsRepeating = false;
        _blinkTimer.Tick += (_, _) => BlinkTick();
        _resizeTimer = DispatcherQueue.CreateTimer();
        _resizeTimer.IsRepeating = false;
        _resizeTimer.Interval = ResizeInterval;
        _resizeTimer.Tick += (_, _) => SendSize();

        Canvas.Draw += OnDraw;
        Canvas.SizeChanged += (_, _) => OnCanvasSizeChanged();
        Canvas.Loaded += (_, _) =>
        {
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
        Activated += OnActivated;
        AppWindow.Closing += (_, e) =>
        {
            // The close button and Alt+F4 ask nvim, which may have unsaved changes; the window
            // closes when nvim exits.
            if (_attached && !_exited)
            {
                e.Cancel = true;
                RequestQuit();
            }
        };
        Closed += (_, _) =>
        {
            _blinkTimer.Stop();
            _resizeTimer.Stop();
            _client?.Terminate();
            _renderer.Dispose();
        };
    }

    // MARK: nvim

    private async void Start()
    {
        _renderer.Apply(CanvasDevice.GetSharedDevice(), GuiFont.Default, 0, Scale);
        StyleInput();
        Input.Focus(FocusState.Programmatic);

        var nvim = NvimLocator.Find(_args.Nvim);
        if (nvim is null)
        {
            ShowStatus("Neoplex could not find nvim.exe.\n\nInstall Neovim (winget install Neovim.Neovim), put it on PATH, "
                + "or start Neoplex with --nvim <path> or NEOPLEX_NVIM set.");
            return;
        }

        // The bundled ConPTY goes first on nvim's PATH, so :terminal gets it. A conpty.dll
        // next to nvim.exe still wins, which is how a user picks their own.
        var conpty = Path.Combine(AppContext.BaseDirectory, "conpty");
        string[] pathPrefix = File.Exists(Path.Combine(conpty, "conpty.dll")) ? [conpty] : [];
        if (pathPrefix.Length == 0) Log.Write("no bundled ConPTY in " + conpty + "; :terminal uses the system one");

        var (cols, rows) = GridSize();
        var client = new NvimClient(new NvimClient.Options
        {
            Executable = nvim,
            PathPrefix = pathPrefix,
            Files = _args.Files,
            Columns = cols,
            Rows = rows,
            AllowOlderNvim = _args.AllowOldNvim,
            RecordPath = _args.RecordPath,
            InstallClipboard = true,
        })
        {
            RequestHandler = (method, args) => ClipboardProvider.Handle(_clipboard, method, args),
        };
        client.Redraw += batch =>
        {
            // Model thread: apply the whole batch, then hand the UI a frozen copy.
            _model.Apply(batch);
            var snapshot = _model.Snapshot();
            DispatcherQueue.TryEnqueue(() => Show(snapshot));
        };
        client.Stderr += line => Log.Write("nvim stderr: " + line);
        client.Closed += code => DispatcherQueue.TryEnqueue(() =>
        {
            _exited = true;
            Log.Write($"nvim exited ({code?.ToString() ?? "unknown"})");
            if (code is 0 or null) Close();
            else ShowStatus($"nvim exited with code {code}.");
        });
        _client = client;
        _requestedSize = (cols, rows);

        try
        {
            var version = await client.StartAsync();
            Log.Write($"attached to nvim {version} at {nvim}");
            _attached = true;
            SendSize();
            if (_pendingOpen.Count > 0)
            {
                client.Open(_pendingOpen);
                _pendingOpen.Clear();
            }
        }
        catch (NvimClient.StartException e)
        {
            ShowStatus(e.Message);
        }
    }

    private void Show(UiModel snapshot)
    {
        var old = _snapshot;
        _snapshot = snapshot;
        // The blink starts over when the cursor moves or changes style, so it is
        // always visible right after typing.
        if (old is null || old.Cursor != snapshot.Cursor || old.CursorStyle != snapshot.CursorStyle) RestartBlink();
        ApplyFonts(snapshot);
        Title = string.IsNullOrEmpty(snapshot.Title) ? "Neoplex" : snapshot.Title;
        Root.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(GridRenderer.ToColor(snapshot.DefaultColors.Background));
        Canvas.ClearColor = GridRenderer.ToColor(snapshot.DefaultColors.Background);
        PlaceInput(snapshot);
        Canvas.Invalidate();
    }

    /// <summary>
    /// Rebuilds the fonts when nvim's guifont or linespace changed, then asks
    /// nvim for the grid size the new cell fits. Names that match no installed
    /// font are reported in nvim, not swapped silently.
    /// </summary>
    private void ApplyFonts(UiModel snapshot)
    {
        var wanted = (snapshot.GuiFont, snapshot.Linespace);
        if (wanted == _renderer.Source) return;
        var missing = _renderer.Apply(CanvasDevice.GetSharedDevice(), wanted.GuiFont, wanted.Linespace, Scale);
        Log.Write($"fonts: {string.Join(", ", _renderer.Families)} at {wanted.GuiFont.Size ?? GridRenderer.DefaultSize}pt, linespace {wanted.Linespace}, scale {Scale}");
        if (missing.Count > 0 && _client is { } client)
        {
            var message = $"Neoplex: no installed font named {string.Join(", ", missing)} (guifont)";
            Log.Write(message);
            client.Rpc.Fire("nvim_echo", MsgPackValue.Array(MsgPackValue.Array(message, "WarningMsg")), true, MsgPackValue.EmptyMap);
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
        if (!_attached || _client is null) return;
        var size = GridSize();
        if (size == _requestedSize) return;
        _requestedSize = size;
        _lastResize = Environment.TickCount64;
        _client.TryResize(size.Cols, size.Rows);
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
        if (Environment.TickCount64 - _lastResize >= ResizeInterval.TotalMilliseconds) SendSize();
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    /// <summary>Device pixels per DIP of the monitor the window is on.</summary>
    private float Scale => (float)(Canvas.XamlRoot?.RasterizationScale ?? 1.0);

    /// <summary>
    /// The window moved to a monitor with another scale: snap the cell to the
    /// new pixel grid, which may change how many cells fit.
    /// </summary>
    private void OnScaleChanged()
    {
        if (Scale == _renderer.Scale) return;
        var (font, linespace) = _renderer.Source;
        _renderer.Apply(CanvasDevice.GetSharedDevice(), font, linespace, Scale);
        Log.Write($"scale {Scale}: cell {_renderer.Metrics.CellWidth}x{_renderer.Metrics.CellHeight}");
        StyleInput();
        if (_snapshot is { } snapshot) PlaceInput(snapshot);
        SendSize();
        Canvas.Invalidate();
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_snapshot is { } snapshot) _renderer.Draw(args.DrawingSession, snapshot, _focused, _cursorOn);
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        _focused = args.WindowActivationState != WindowActivationState.Deactivated;
        if (_attached) _client?.SetFocus(_focused);
        if (_focused) Input.Focus(FocusState.Programmatic);
        RestartBlink();
        Canvas.Invalidate();
    }

    // MARK: Cursor blink

    private readonly DispatcherQueueTimer _blinkTimer;
    /// <summary>False while a blinking cursor is in its off phase.</summary>
    private bool _cursorOn = true;

    /// <summary>Shows the cursor and starts its blink over. Only the focused window blinks.</summary>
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
        Activate();
        if (_attached && !_exited && _client is { } client) client.Open(paths);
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
        if (_client is null || !_attached) return;

        var press = Win32.DescribeKey(vk, e.KeyStatus.ScanCode);
        switch (KeyTranslator.Translate(press))
        {
            case KeyAction.Input input:
                _client.Input(input.Keys);
                e.Handled = true;
                break;
            case KeyAction.Text:
                // The input box types it, which handles dead keys, AltGr and the emoji panel.
                break;
            case KeyAction.AppShortcut shortcut:
                if (shortcut.Command != AppCommand.System) e.Handled = true;
                Run(shortcut.Command);
                break;
        }
    }

    /// <summary>Sends what the input box holds to nvim and empties it.</summary>
    private void SendTypedText()
    {
        var text = Input.Text;
        if (text.Length == 0) return;
        Input.Text = "";
        if (_client is null || !_attached) return;
        // Named keys and chords went through KeyDown; a control character here is a leftover.
        text = string.Concat(text.Where(c => c >= ' ' && c != '\x7f'));
        if (text.Length > 0) _client.Input(KeyTranslator.Escape(text));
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
        var cursor = snapshot.Cursor;
        InputBorder.Margin = new Thickness(GridRenderer.Padding + cursor.Col * m.CellWidth, GridRenderer.Padding + cursor.Row * m.CellHeight, 0, 0);
        var colors = snapshot.DefaultColors;
        InputBorder.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(GridRenderer.ToColor(colors.Background));
        Input.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(GridRenderer.ToColor(colors.Foreground));
    }

    private DateTime _quitRequested;

    /// <summary>Asks nvim to quit, with a prompt for unsaved changes. The window closes when nvim exits.</summary>
    private void RequestQuit()
    {
        // The close button and Alt+F4 can both ask for one press; one prompt is enough.
        if (DateTime.UtcNow - _quitRequested < TimeSpan.FromMilliseconds(500)) return;
        _quitRequested = DateTime.UtcNow;
        _client?.Input(@"<C-\><C-N><Cmd>confirm qa<CR>");
    }

    private void Run(AppCommand command)
    {
        switch (command)
        {
            case AppCommand.NewWindow:
                new MainWindow(_args with { Files = [] }).Activate();
                break;
            case AppCommand.CloseWindow:
                RequestQuit();
                break;
            case AppCommand.System:
                break;
            default:
                // Text size (W6), the switcher (W4b) and settings (W8) come later.
                Log.Write($"app shortcut {command} does nothing yet");
                break;
        }
    }

    // MARK: Mouse

    private string? _mouseButton;
    private (int Row, int Col) _mouseCell;
    private double _wheelX, _wheelY;

    private bool MouseActive => _attached && _client is not null && _snapshot is { MouseEnabled: true };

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
        if (!MouseActive) return;
        var props = e.GetCurrentPoint(Canvas).Properties;
        _mouseButton = props.IsLeftButtonPressed ? "left" : props.IsRightButtonPressed ? "right" : props.IsMiddleButtonPressed ? "middle" : null;
        if (_mouseButton is null) return;
        Canvas.CapturePointer(e.Pointer);
        _mouseCell = CellAt(e);
        _client!.InputMouse(_mouseButton, "press", MouseModifiers(e), _mouseCell.Row, _mouseCell.Col);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_mouseButton is null || !MouseActive) return;
        var cell = CellAt(e);
        if (cell == _mouseCell) return;
        _mouseCell = cell;
        _client!.InputMouse(_mouseButton, "drag", MouseModifiers(e), cell.Row, cell.Col);
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_mouseButton is null) return;
        Canvas.ReleasePointerCapture(e.Pointer);
        if (MouseActive)
        {
            var cell = CellAt(e);
            _client!.InputMouse(_mouseButton, "release", MouseModifiers(e), cell.Row, cell.Col);
        }
        _mouseButton = null;
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!MouseActive) return;
        var props = e.GetCurrentPoint(Canvas).Properties;
        var cell = CellAt(e);
        // 120 is one notch; precision touchpads send smaller steps, which add up.
        const double notch = 120;
        if (props.IsHorizontalMouseWheel)
        {
            _wheelX += props.MouseWheelDelta;
            for (; _wheelX >= notch; _wheelX -= notch) _client!.InputMouse("wheel", "right", MouseModifiers(e), cell.Row, cell.Col);
            for (; _wheelX <= -notch; _wheelX += notch) _client!.InputMouse("wheel", "left", MouseModifiers(e), cell.Row, cell.Col);
        }
        else
        {
            _wheelY += props.MouseWheelDelta;
            for (; _wheelY >= notch; _wheelY -= notch) _client!.InputMouse("wheel", "up", MouseModifiers(e), cell.Row, cell.Col);
            for (; _wheelY <= -notch; _wheelY += notch) _client!.InputMouse("wheel", "down", MouseModifiers(e), cell.Row, cell.Col);
        }
        e.Handled = true;
    }
}
