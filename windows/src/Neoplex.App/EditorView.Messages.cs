using System.Numerics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Neoplex.Core.Model;
using Windows.UI;
using Grid = Microsoft.UI.Xaml.Controls.Grid;

namespace Neoplex.App;

/// <summary>
/// nvim's messages and command line, drawn natively (<c>ext_messages</c> and
/// <c>ext_cmdline</c>, M10b and M10c). nvim owns all of it: keys still go to
/// nvim, and these views only show nvim's state. Short messages are toasts
/// that fade; long ones (lists, shell output, <c>:messages</c>) go in a panel
/// that stays until the next key, as nvim's "Press ENTER" would. When noice.nvim
/// or ui2 draws messages inside nvim, Neoplex draws none of this.
/// </summary>
public sealed partial class EditorView
{
    private static readonly TimeSpan ToastTime = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ToastErrorTime = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ToastBriefTime = TimeSpan.FromSeconds(2);
    /// <summary>The most toasts on screen at once; older ones give way.</summary>
    private const int MaxToasts = 4;
    /// <summary>Space between the overlays and the editor's edges, in DIPs.</summary>
    private const double OverlayInset = 12;
    /// <summary>Space between the cmdline box and the top of the editor, in DIPs.</summary>
    private const double CmdlineTop = 40;

    /// <summary>What draws messages inside nvim: "noice", "ui2", or empty when Neoplex does.</summary>
    private string _messagesOwner = "";
    /// <summary>Serials of messages the user has seen off: timed-out toasts and closed panels.</summary>
    private readonly HashSet<long> _dismissedMessages = [];
    private readonly Dictionary<long, DispatcherQueueTimer> _toastTimers = [];
    private readonly Dictionary<long, Border> _toastViews = [];
    /// <summary>Serials of what the panel shows now, the history included; empty when it is closed.</summary>
    private long[] _panelSerials = [];
    /// <summary>Set when ':' is typed over the panel: the panel closes once that command line does, unless new output came.</summary>
    private long? _panelCloseAfterCmdline;
    /// <summary>Characters before the cmdline's text (firstc, prompt, indent), for anchoring the wildmenu.</summary>
    private int _cmdlineLead;

    /// <summary>True while Neoplex draws a command line, so the grid cursor hides.</summary>
    private bool ShowsCmdline => _messagesOwner.Length == 0 && _snapshot?.Cmdline is not null;

    private void InitMessages()
    {
        MessagePanelClose.Click += (_, _) =>
        {
            DismissPanel();
            Input.Focus(FocusState.Programmatic);
        };
        // The toasts sit above the panel, so they move when it changes size.
        MessagePanel.SizeChanged += (_, _) =>
        {
            if (_snapshot is { } snapshot) PlaceMessageOverlays(snapshot);
        };
    }

    /// <summary>Brings the cmdline, toasts, panel and mode text in line with the snapshot.</summary>
    private void UpdateMessages(UiModel snapshot, UiModel? old)
    {
        string owner = Client?.MessagesOwner ?? _messagesOwner;
        bool ownerChanged = owner != _messagesOwner;
        if (ownerChanged) Log.Write($"messages drawn by {(owner.Length == 0 ? "neoplex" : owner)}");
        _messagesOwner = owner;
        bool restyle = ownerChanged || old is null || old.DefaultColors != snapshot.DefaultColors
            || !ReferenceEquals(old.Highlights, snapshot.Highlights);

        // ':' over the panel ran a command; once its line closes the panel goes, keeping anything newer.
        if (_panelCloseAfterCmdline is { } before && old?.Cmdline is not null && snapshot.Cmdline is null)
        {
            _panelCloseAfterCmdline = null;
            foreach (var serial in _panelSerials.Where(s => s <= before)) _dismissedMessages.Add(serial);
        }

        bool messagesChanged = restyle || old?.Messages != snapshot.Messages || old?.MessageHistory != snapshot.MessageHistory;
        if (messagesChanged)
        {
            // Forget dismissals of messages nvim no longer has.
            var live = snapshot.Messages.Select(m => m.Serial).ToHashSet();
            if (snapshot.MessageHistory is { } history) live.Add(history.Serial);
            _dismissedMessages.IntersectWith(live);
        }
        UpdatePanel(snapshot, restyle);
        if (messagesChanged) UpdateToasts(snapshot, restyle);
        if (restyle || old?.Cmdlines != snapshot.Cmdlines || old?.CmdlineBlock != snapshot.CmdlineBlock || old?.Messages != snapshot.Messages)
            UpdateCmdline(snapshot);
        if (restyle || old?.Showmode != snapshot.Showmode || old?.Showcmd != snapshot.Showcmd || old?.Ruler != snapshot.Ruler)
            UpdateModeText(snapshot);
        PlaceMessageOverlays(snapshot);
    }

    /// <summary>
    /// A key is about to go to nvim. Outside the command line, it closes the
    /// panel, except ':', which keeps it up while the next command is typed.
    /// </summary>
    private void NoteKeyForMessages(string keys)
    {
        if (_panelSerials.Length == 0 || _snapshot?.Cmdline is not null) return;
        if (keys == ":") _panelCloseAfterCmdline = _panelSerials.Max();
        else DismissPanel();
    }

    private void DismissPanel()
    {
        if (_panelSerials.Length == 0) return;
        foreach (var serial in _panelSerials) _dismissedMessages.Add(serial);
        _panelCloseAfterCmdline = null;
        if (_snapshot is { } snapshot) UpdatePanel(snapshot, false);
    }

    // MARK: Toasts

    /// <summary>Kinds not worth a toast: the search the user just typed, and the confirm() question, which the cmdline box shows.</summary>
    private static bool ShowsAsToast(Message m) => m.Kind is not ("search_cmd" or "confirm") && m.Text.Trim().Length > 0;

    private static TimeSpan ToastDuration(Message m) => m.Level switch
    {
        MessageLevel.Error or MessageLevel.Warning => ToastErrorTime,
        _ when m.Kind is "search_count" or "bufwrite" or "undo" or "quickfix" => ToastBriefTime,
        _ => ToastTime,
    };

    private void UpdateToasts(UiModel snapshot, bool restyle)
    {
        var shown = _messagesOwner.Length == 0
            ? snapshot.Messages.Where(m => !m.IsLong && ShowsAsToast(m) && !_dismissedMessages.Contains(m.Serial)).TakeLast(MaxToasts).ToList()
            : [];
        var keep = shown.Select(m => m.Serial).ToHashSet();
        foreach (var serial in _toastViews.Keys.Where(s => restyle || !keep.Contains(s)).ToList())
        {
            Toasts.Children.Remove(_toastViews[serial]);
            _toastViews.Remove(serial);
        }
        foreach (var serial in _toastTimers.Keys.Where(s => !keep.Contains(s)).ToList())
        {
            _toastTimers[serial].Stop();
            _toastTimers.Remove(serial);
        }
        for (int i = 0; i < shown.Count; i++)
        {
            var message = shown[i];
            if (_toastViews.TryGetValue(message.Serial, out var view))
            {
                int at = Toasts.Children.IndexOf(view);
                if (at != i)
                {
                    Toasts.Children.RemoveAt(at);
                    Toasts.Children.Insert(i, view);
                }
            }
            else
            {
                view = Toast(snapshot, message);
                _toastViews[message.Serial] = view;
                Toasts.Children.Insert(i, view);
            }
            if (!_toastTimers.ContainsKey(message.Serial)) StartToastTimer(message);
        }
    }

    private void StartToastTimer(Message message)
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.Interval = ToastDuration(message);
        timer.Tick += (_, _) => DismissToast(message.Serial);
        _toastTimers[message.Serial] = timer;
        timer.Start();
    }

    private void DismissToast(long serial)
    {
        _dismissedMessages.Add(serial);
        if (_snapshot is { } snapshot) UpdateToasts(snapshot, false);
    }

    private Border Toast(UiModel snapshot, Message message)
    {
        var (fg, bg) = PopupColors(snapshot, "NormalFloat", "Normal");
        Color? accent = message.Level switch
        {
            MessageLevel.Error => PopupColors(snapshot, "ErrorMsg", "Normal").Fg,
            MessageLevel.Warning => PopupColors(snapshot, "WarningMsg", "Normal").Fg,
            _ => null,
        };
        var text = StyledBlock(snapshot, message.Content, fg);
        text.TextWrapping = TextWrapping.Wrap;
        text.MaxLines = 6;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (accent is { } a)
            row.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 3, RadiusX = 1.5, RadiusY = 1.5, Fill = new SolidColorBrush(a) });
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var toast = Card(bg, row);
        toast.Padding = new Thickness(accent is null ? 2 : 8, 8, 14, 8);
        toast.HorizontalAlignment = HorizontalAlignment.Right;
        // A click sees it off early.
        toast.Tapped += (_, e) =>
        {
            e.Handled = true;
            DismissToast(message.Serial);
            Input.Focus(FocusState.Programmatic);
        };
        return toast;
    }

    // MARK: Panel

    /// <summary>Shows the long messages and :messages output the user hasn't closed, oldest first.</summary>
    private void UpdatePanel(UiModel snapshot, bool restyle)
    {
        var items = new List<(long Serial, Func<UIElement> Build)>();
        if (_messagesOwner.Length == 0)
        {
            var (fg, _) = PopupColors(snapshot, "NormalFloat", "Normal");
            foreach (var m in snapshot.Messages)
                if (m.IsLong && m.Kind != "confirm" && !_dismissedMessages.Contains(m.Serial))
                    items.Add((m.Serial, () => PanelText(snapshot, m.Content, fg)));
            if (snapshot.MessageHistory is { } history && !_dismissedMessages.Contains(history.Serial))
                items.Add((history.Serial, () =>
                {
                    var list = new StackPanel();
                    foreach (var entry in history.Entries) list.Children.Add(PanelText(snapshot, entry.Content, fg));
                    return list;
                }));
            items.Sort((a, b) => a.Serial.CompareTo(b.Serial));
        }
        var serials = items.Select(i => i.Serial).ToArray();
        if (!restyle && serials.SequenceEqual(_panelSerials)) return;
        bool grew = serials.Except(_panelSerials).Any();
        _panelSerials = serials;
        if (serials.Length == 0)
        {
            _panelCloseAfterCmdline = null;
            MessagePanel.Visibility = Visibility.Collapsed;
            MessagePanelLines.Children.Clear();
            return;
        }
        MessagePanel.Background = new SolidColorBrush(PopupColors(snapshot, "NormalFloat", "Normal").Bg);
        MessagePanelLines.Children.Clear();
        foreach (var (_, build) in items) MessagePanelLines.Children.Add(build());
        MessagePanel.Visibility = Visibility.Visible;
        // New output shows its end, as nvim's pager would.
        if (grew)
            DispatcherQueue.TryEnqueue(() => MessagePanelScroll.ChangeView(0, MessagePanelScroll.ScrollableHeight, null, true));
    }

    private TextBlock PanelText(UiModel snapshot, IReadOnlyList<StyledChunk> content, Color fg)
    {
        var text = StyledBlock(snapshot, content, fg);
        text.TextWrapping = TextWrapping.NoWrap;
        text.IsTextSelectionEnabled = true;
        return text;
    }

    // MARK: Command line

    private void UpdateCmdline(UiModel snapshot)
    {
        var cmdline = _messagesOwner.Length == 0 ? snapshot.Cmdline : null;
        if (cmdline is null)
        {
            CmdlineBorder.Visibility = Visibility.Collapsed;
            CmdlineLines.Children.Clear();
            return;
        }
        var (fg, bg) = PopupColors(snapshot, "NormalFloat", "Normal");
        CmdlineBorder.Background = new SolidColorBrush(bg);
        CmdlineLines.Children.Clear();
        // The question a confirm() or :confirm prompt answers.
        foreach (var m in snapshot.Messages.Where(m => m.Kind == "confirm"))
        {
            var question = StyledBlock(snapshot, m.Content, fg);
            question.TextWrapping = TextWrapping.Wrap;
            question.Margin = new Thickness(0, 0, 0, 4);
            CmdlineLines.Children.Add(question);
        }
        // The lines of a :function or :if typed so far.
        foreach (var line in snapshot.CmdlineBlock)
        {
            var block = StyledBlock(snapshot, line, fg);
            block.Opacity = 0.75;
            CmdlineLines.Children.Add(block);
        }
        // Outer lines a nested one (<C-r>=) was opened from, as context.
        foreach (var outer in snapshot.Cmdlines.Take(snapshot.Cmdlines.Count - 1))
        {
            StyledChunk[] chunks = [new StyledChunk(0, outer.FirstChar + outer.Prompt), .. outer.Content];
            var context = StyledBlock(snapshot, chunks, fg);
            context.Opacity = 0.6;
            CmdlineLines.Children.Add(context);
        }
        CmdlineLines.Children.Add(CmdlineText(snapshot, cmdline, fg, bg));
        CmdlineBorder.Visibility = Visibility.Visible;
    }

    /// <summary>The line being typed, with a block cursor at nvim's cursor and any pending special character.</summary>
    private RichTextBlock CmdlineText(UiModel snapshot, Cmdline cmdline, Color fg, Color bg)
    {
        string lead = cmdline.FirstChar + cmdline.Prompt + new string(' ', Math.Max(0, cmdline.Indent));
        _cmdlineLead = lead.Length;
        int cursor = cmdline.CursorIndex;
        var (before, after) = SplitAt(cmdline.Content, cursor);
        var pieces = new List<StyledChunk>(before);
        if (cmdline.SpecialChar.Length > 0)
        {
            // Shown at the cursor: before its character, or over it.
            pieces.Add(new StyledChunk(0, cmdline.SpecialChar));
            if (!cmdline.SpecialShift) after = SplitAt(after, NextCharLength(StyledText.Plain(after))).After;
        }
        pieces.AddRange(after);

        var paragraph = new Paragraph();
        if (lead.Length > 0)
        {
            var prompt = new Run { Text = lead };
            if (cmdline.Prompt.Length > 0 && FindGroupColor(snapshot, "Question") is { } question) prompt.Foreground = new SolidColorBrush(question);
            paragraph.Inlines.Add(prompt);
        }
        foreach (var piece in pieces) paragraph.Inlines.Add(StyledRun(snapshot, piece));
        string all = lead + StyledText.Plain(pieces);
        int caret = lead.Length + cursor;
        // A cursor past the end sits on a space.
        if (caret >= all.Length)
        {
            paragraph.Inlines.Add(new Run { Text = " " });
            all += " ";
        }
        var text = new RichTextBlock
        {
            FontFamily = GridFont(),
            FontSize = GridFontSize(),
            Foreground = new SolidColorBrush(fg),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = false,
        };
        text.Blocks.Add(paragraph);
        var highlighter = new TextHighlighter { Foreground = new SolidColorBrush(bg), Background = new SolidColorBrush(fg) };
        highlighter.Ranges.Add(new TextRange { StartIndex = caret, Length = NextCharLength(all[caret..]) });
        text.TextHighlighters.Add(highlighter);
        return text;
    }

    /// <summary>The chunks before and after a character index into their joined text.</summary>
    private static (List<StyledChunk> Before, List<StyledChunk> After) SplitAt(IReadOnlyList<StyledChunk> chunks, int index)
    {
        var before = new List<StyledChunk>();
        var after = new List<StyledChunk>();
        int at = 0;
        foreach (var chunk in chunks)
        {
            int start = at;
            at += chunk.Text.Length;
            if (at <= index) before.Add(chunk);
            else if (start >= index) after.Add(chunk);
            else
            {
                before.Add(chunk with { Text = chunk.Text[..(index - start)] });
                after.Add(chunk with { Text = chunk.Text[(index - start)..] });
            }
        }
        return (before, after);
    }

    /// <summary>1, or 2 for a character made of a surrogate pair; 0 for empty text.</summary>
    private static int NextCharLength(string text) =>
        text.Length == 0 ? 0 : char.IsHighSurrogate(text[0]) && text.Length > 1 ? 2 : 1;

    /// <summary>
    /// Where the wildmenu goes for a popup menu on the cmdline (grid -1): under
    /// column <paramref name="col"/> of the line, or null when no line is shown.
    /// </summary>
    private (double X, double Top, double Bottom)? CmdlineAnchor(int col)
    {
        if (CmdlineBorder.Visibility != Visibility.Visible) return null;
        var m = _renderer.Metrics;
        CmdlineBorder.Measure(new Windows.Foundation.Size(CmdlineBorder.Width, double.PositiveInfinity));
        var margin = CmdlineBorder.Margin;
        double x = margin.Left + CmdlineBorder.BorderThickness.Left + CmdlineBorder.Padding.Left + (_cmdlineLead + col) * m.CellWidth - 9;
        return (x, margin.Top, margin.Top + CmdlineBorder.DesiredSize.Height);
    }

    // MARK: Mode text

    /// <summary>'showmode' at the bottom left; 'showcmd' and the ruler at the bottom right.</summary>
    private void UpdateModeText(UiModel snapshot)
    {
        bool draw = _messagesOwner.Length == 0;
        var (fg, bg) = PopupColors(snapshot, "NormalFloat", "Normal");
        Fill(ShowmodeBorder, ShowmodeText, draw ? snapshot.Showmode : []);
        IReadOnlyList<StyledChunk> right = snapshot.Ruler.Count == 0 ? snapshot.Showcmd
            : snapshot.Showcmd.Count == 0 ? snapshot.Ruler
            : (StyledChunk[])[.. snapshot.Showcmd, new StyledChunk(0, "   "), .. snapshot.Ruler];
        Fill(ShowcmdBorder, ShowcmdText, draw ? right : []);

        void Fill(Border border, TextBlock text, IReadOnlyList<StyledChunk> content)
        {
            if (StyledText.Plain(content).Trim().Length == 0)
            {
                border.Visibility = Visibility.Collapsed;
                return;
            }
            border.Background = new SolidColorBrush(bg);
            text.FontFamily = GridFont();
            text.FontSize = GridFontSize();
            text.Foreground = new SolidColorBrush(fg);
            text.Inlines.Clear();
            foreach (var chunk in content) text.Inlines.Add(StyledRun(snapshot, chunk));
            border.Visibility = Visibility.Visible;
        }
    }

    // MARK: Layout

    /// <summary>
    /// Puts the overlays in place for the editor's size: the cmdline near the
    /// top, centered; the rest along the bottom, above nvim's last row so the
    /// statusline stays in view.
    /// </summary>
    private void PlaceMessageOverlays(UiModel snapshot)
    {
        double width = Canvas.ActualWidth, height = Canvas.ActualHeight;
        if (width <= 0 || height <= 0) return;
        var m = _renderer.Metrics;
        int rows = snapshot.Grids.TryGetValue(1, out var grid) ? grid.Height : 0;
        double lastRowTop = GridRenderer.Padding + Math.Max(0, rows - 1) * m.CellHeight;
        double bottom = Math.Max(OverlayInset, height - lastRowTop + 6);

        double cmdlineWidth = Math.Max(0, Math.Min(width - 2 * OverlayInset, Math.Max(Math.Min(560, width - 2 * OverlayInset), width * 0.6)));
        CmdlineBorder.Width = cmdlineWidth;
        CmdlineBorder.Margin = new Thickness((width - cmdlineWidth) / 2, Math.Min(CmdlineTop, height / 4), 0, 0);

        ShowmodeBorder.Margin = new Thickness(OverlayInset, 0, 0, bottom);
        ShowcmdBorder.Margin = new Thickness(0, 0, OverlayInset, bottom);
        double pill = ShowmodeBorder.Visibility == Visibility.Visible || ShowcmdBorder.Visibility == Visibility.Visible
            ? m.CellHeight + 12 : 0;
        MessagePanel.Margin = new Thickness(OverlayInset, 0, OverlayInset, bottom + pill);
        MessagePanel.MaxHeight = Math.Max(m.CellHeight * 3, height * 0.6);
        Toasts.Margin = new Thickness(OverlayInset, 0, OverlayInset,
            bottom + pill + (MessagePanel.Visibility == Visibility.Visible ? MessagePanel.ActualHeight + 6 : 0));
    }

    // MARK: Text

    private FontFamily GridFont() => new(string.Join(", ", _renderer.Families));

    private double GridFontSize() => (_renderer.Source.Font.Size ?? GridRenderer.DefaultSize) * 96 / 72;

    /// <summary>A text block in the grid's font with each chunk in its own highlight, line breaks kept.</summary>
    private TextBlock StyledBlock(UiModel snapshot, IReadOnlyList<StyledChunk> content, Color fg)
    {
        var block = new TextBlock
        {
            FontFamily = GridFont(),
            FontSize = GridFontSize(),
            Foreground = new SolidColorBrush(fg),
            TextWrapping = TextWrapping.NoWrap,
        };
        var lines = StyledText.Lines(content);
        // A trailing newline ends the last line; it doesn't start an empty one.
        if (lines.Count > 1 && lines[^1].Count == 0) lines.RemoveAt(lines.Count - 1);
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0) block.Inlines.Add(new LineBreak());
            foreach (var chunk in lines[i]) block.Inlines.Add(StyledRun(snapshot, chunk));
        }
        return block;
    }

    /// <summary>A run with a chunk's foreground, weight, slant and lines. Backgrounds are left to the card.</summary>
    private static Run StyledRun(UiModel snapshot, StyledChunk chunk)
    {
        var run = new Run { Text = chunk.Text };
        if (chunk.AttrId <= 0) return run;
        var a = snapshot.Attributes(chunk.AttrId);
        if ((a.Reverse ? a.Background ?? snapshot.DefaultColors.Background : a.Foreground) is uint color)
            run.Foreground = new SolidColorBrush(GridRenderer.ToColor(color));
        if (a.Bold) run.FontWeight = FontWeights.Bold;
        if (a.Italic) run.FontStyle = Windows.UI.Text.FontStyle.Italic;
        var decorations = Windows.UI.Text.TextDecorations.None;
        if (a.Underline is not null) decorations |= Windows.UI.Text.TextDecorations.Underline;
        if (a.Strikethrough) decorations |= Windows.UI.Text.TextDecorations.Strikethrough;
        if (decorations != Windows.UI.Text.TextDecorations.None) run.TextDecorations = decorations;
        return run;
    }

    /// <summary>A highlight group's foreground, or null when the colorscheme doesn't give it one.</summary>
    private static Color? FindGroupColor(UiModel snapshot, string group) =>
        snapshot.HighlightGroups.TryGetValue(group, out var id) && id > 0 && snapshot.Attributes(id).Foreground is uint fg
            ? GridRenderer.ToColor(fg)
            : null;

    /// <summary>A Fluent card like the popup menu's: rounded, outlined, raised with a shadow.</summary>
    private static Border Card(Color background, UIElement child) => new()
    {
        Background = new SolidColorBrush(background),
        BorderBrush = (Brush)Application.Current.Resources["SurfaceStrokeColorFlyoutBrush"],
        BorderThickness = new Thickness(1),
        CornerRadius = (CornerRadius)Application.Current.Resources["OverlayCornerRadius"],
        Translation = new Vector3(0, 0, 32),
        Shadow = new ThemeShadow(),
        Child = child,
    };
}
