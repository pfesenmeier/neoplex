using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Neoplex.Core.Input;
using Neoplex.Core.Model;
using Neoplex.Core.MsgPack;
using Neoplex.Core.Nvim;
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
    private (int Cols, int Rows) _requestedSize;
    private bool _focused = true;

    public MainWindow(AppArguments args)
    {
        _args = args;
        InitializeComponent();

        var scale = Win32.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(1000 * scale), (int)(680 * scale)));

        Canvas.Draw += OnDraw;
        Canvas.SizeChanged += (_, _) => SendSize();
        Canvas.Loaded += (_, _) => Start();
        Canvas.PreviewKeyDown += OnKeyDown;
        Canvas.CharacterReceived += OnCharacterReceived;
        Canvas.PointerPressed += OnPointerPressed;
        Canvas.PointerMoved += OnPointerMoved;
        Canvas.PointerReleased += OnPointerReleased;
        Canvas.PointerWheelChanged += OnPointerWheelChanged;
        Activated += OnActivated;
        Closed += (_, _) =>
        {
            _client?.Terminate();
            _renderer.Dispose();
        };
    }

    // MARK: nvim

    private async void Start()
    {
        _renderer.Apply(CanvasDevice.GetSharedDevice(), GuiFont.Default, 0);
        Canvas.Focus(FocusState.Programmatic);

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
        });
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
        }
        catch (NvimClient.StartException e)
        {
            ShowStatus(e.Message);
        }
    }

    private void Show(UiModel snapshot)
    {
        _snapshot = snapshot;
        ApplyFonts(snapshot);
        Title = string.IsNullOrEmpty(snapshot.Title) ? "Neoplex" : snapshot.Title;
        Root.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(GridRenderer.ToColor(snapshot.DefaultColors.Background));
        Canvas.ClearColor = GridRenderer.ToColor(snapshot.DefaultColors.Background);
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
        var missing = _renderer.Apply(CanvasDevice.GetSharedDevice(), wanted.GuiFont, wanted.Linespace);
        Log.Write($"fonts: {string.Join(", ", _renderer.Families)} at {wanted.GuiFont.Size ?? GridRenderer.DefaultSize}pt, linespace {wanted.Linespace}");
        if (missing.Count > 0 && _client is { } client)
        {
            var message = $"Neoplex: no installed font named {string.Join(", ", missing)} (guifont)";
            Log.Write(message);
            client.Rpc.Fire("nvim_echo", MsgPackValue.Array(MsgPackValue.Array(message, "WarningMsg")), true, MsgPackValue.EmptyMap);
        }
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
        _client.TryResize(size.Cols, size.Rows);
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_snapshot is { } snapshot) _renderer.Draw(args.DrawingSession, snapshot, _focused);
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        _focused = args.WindowActivationState != WindowActivationState.Deactivated;
        if (_attached) _client?.SetFocus(_focused);
        if (_focused) Canvas.Focus(FocusState.Programmatic);
        Canvas.Invalidate();
    }

    // MARK: Keyboard

    /// <summary>
    /// Set when KeyDown sent the key itself, so the WM_CHAR that Windows
    /// generates for the same key (Enter, Tab, Ctrl+A …) isn't sent again.
    /// </summary>
    private bool _suppressCharacters;
    private char _highSurrogate;

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        int vk = (int)e.Key;
        if (Win32.IsModifierKey(vk)) return;
        _suppressCharacters = false;
        if (_client is null || !_attached) return;

        var press = Win32.DescribeKey(vk, e.KeyStatus.ScanCode);
        switch (KeyTranslator.Translate(press))
        {
            case KeyAction.Input input:
                _client.Input(input.Keys);
                _suppressCharacters = true;
                e.Handled = true;
                break;
            case KeyAction.Text:
                // Typing comes through CharacterReceived, which handles dead keys and the emoji panel.
                break;
            case KeyAction.AppShortcut:
                break;
        }
    }

    private void OnCharacterReceived(UIElement sender, CharacterReceivedRoutedEventArgs e)
    {
        e.Handled = true;
        if (_suppressCharacters || _client is null || !_attached) return;
        char c = e.Character;
        string text;
        if (char.IsHighSurrogate(c))
        {
            _highSurrogate = c;
            return;
        }
        if (char.IsLowSurrogate(c) && _highSurrogate != 0)
        {
            text = new string([_highSurrogate, c]);
            _highSurrogate = '\0';
        }
        else
        {
            _highSurrogate = '\0';
            // Control characters arrive here for chords KeyDown already sent.
            if (c < ' ' || c == '\x7f') return;
            text = c.ToString();
        }
        _client.Input(KeyTranslator.Escape(text));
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
        Canvas.Focus(FocusState.Pointer);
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
