using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Fuzzy = Neoplex.Core.Model.Fuzzy;
using Grid = Microsoft.UI.Xaml.Controls.Grid;
using Windows.System;

namespace Neoplex.App;

/// <summary>One row of the server picker.</summary>
/// <param name="Text">What the row says, and most of what typing matches.</param>
/// <param name="Detail">Dimmed on the right: what kind of row it is (open, running, recent…).</param>
/// <param name="Run">What Enter or a click does. The picker has closed by then.</param>
/// <param name="Group">The heading it sits under: where the server lives ("Windows", "WSL · Ubuntu", "Remote"). Null for rows above every group.</param>
/// <param name="Enabled">False for a row that is shown but can't be run yet; it is dimmed and skipped by the selection.</param>
public sealed record PickerItem(string Text, string Detail, Action Run, string? ToolTip = null, string? Group = null, bool Enabled = true);

/// <summary>
/// The server picker, in the pane that slides in over the editor. It works
/// like mini.pick: typing narrows the rows, Up and Down (or Ctrl+N and
/// Ctrl+P) move the selection, Enter runs the selected row and Escape closes.
/// Rows sit under a heading for where their server lives, in the order the
/// groups first appear; typing keeps that grouping and hides empty groups.
/// </summary>
public sealed partial class ServerPicker : Grid
{
    /// <summary>Escape, or a row was run: the pane should close.</summary>
    public event Action? CloseRequested;

    private readonly TextBox _query = new()
    {
        PlaceholderText = "Servers",
        Margin = new Thickness(12, 12, 12, 8),
    };
    private readonly ListView _list = new()
    {
        SelectionMode = ListViewSelectionMode.Single,
        IsItemClickEnabled = true,
        ItemContainerTransitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection(),
        // The query box keeps the keyboard; the list only shows the selection.
        IsTabStop = false,
        AllowFocusOnInteraction = false,
    };
    private readonly TextBlock _status = new()
    {
        Margin = new Thickness(16, 4, 16, 12),
        FontSize = 12,
        Opacity = 0.6,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private List<PickerItem> _items = [];
    /// <summary>The rows that can be selected, in list order.</summary>
    private List<PickerItem> _shown = [];
    /// <summary>The list's items: a row, or null for a heading.</summary>
    private readonly List<PickerItem?> _rows = [];

    public ServerPicker()
    {
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Children.Add(_query);
        SetRow(_list, 1);
        Children.Add(_list);
        SetRow(_status, 2);
        Children.Add(_status);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_query, "Find a server");

        _query.TextChanged += (_, _) => Refilter();
        _query.PreviewKeyDown += OnQueryKeyDown;
        _list.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is ListViewItem { Tag: PickerItem { Enabled: true } item }) Run(item);
        };
    }

    /// <summary>Empties the query and the rows, for a fresh open.</summary>
    public void Reset(IEnumerable<PickerItem> items, string status)
    {
        _items = [.. items];
        _query.Text = "";
        Refilter();
        SetStatus(status);
    }

    /// <summary>
    /// Discovery adds rows, usually into the groups already shown. The
    /// selected row stays selected.
    /// </summary>
    public void AddServers(List<PickerItem> servers, string status)
    {
        SetStatus(status);
        if (servers.Count == 0) return;
        var selected = SelectedItem;
        // Each new row goes after the last row of its group, so groups stay together.
        foreach (var server in servers)
        {
            int last = _items.FindLastIndex(i => i.Group == server.Group);
            _items.Insert(last < 0 ? _items.Count : last + 1, server);
        }
        Render();
        int index = selected is null ? -1 : _shown.IndexOf(selected);
        Select(index < 0 ? FirstEnabled() : index);
    }

    private PickerItem? SelectedItem =>
        _list.SelectedIndex >= 0 && _list.SelectedIndex < _rows.Count ? _rows[_list.SelectedIndex] : null;

    public void FocusQuery() => _query.Focus(FocusState.Programmatic);

    private void SetStatus(string status)
    {
        // Keep a line reserved so discovery never resizes the list viewport.
        _status.Text = status.Length == 0 ? " " : status;
    }

    /// <summary>The rows typing matches, best first within each group, groups in their first order.</summary>
    private List<PickerItem> Matches()
    {
        var matches = Fuzzy.Filter(_query.Text, _items, i => $"{i.Text} {i.Detail} {i.Group}");
        var order = _items.Select(i => i.Group).Distinct().ToList();
        return [.. matches.Select((m, i) => (m, i)).OrderBy(x => order.IndexOf(x.m.Group)).ThenBy(x => x.i).Select(x => x.m)];
    }

    private void Refilter()
    {
        Render();
        Select(FirstEnabled());
    }

    /// <summary>Rebuilds the list from the matches, with a heading before each group.</summary>
    private void Render()
    {
        _shown = Matches();
        _list.Items.Clear();
        _rows.Clear();
        string? group = null;
        foreach (var item in _shown)
        {
            if (item.Group is { } g && g != group)
            {
                _list.Items.Add(Heading(g));
                _rows.Add(null);
            }
            group = item.Group;
            _list.Items.Add(Row(item));
            _rows.Add(item);
        }
    }

    private int FirstEnabled() => _shown.FindIndex(i => i.Enabled);

    private static ListViewItem Heading(string text) => new()
    {
        Content = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Opacity = 0.7,
            Margin = new Thickness(0, 6, 0, 0),
        },
        IsEnabled = false,
        IsHitTestVisible = false,
        MinHeight = 28,
    };

    private static ListViewItem Row(PickerItem item)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new TextBlock { Text = item.Text, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        var detail = new TextBlock { Text = item.Detail, Opacity = 0.6, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        SetColumn(detail, 1);
        grid.Children.Add(detail);
        var row = new ListViewItem { Content = grid, Tag = item, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        if (!item.Enabled) grid.Opacity = 0.5;
        if (item.ToolTip is { } tip) ToolTipService.SetToolTip(row, tip);
        return row;
    }

    /// <summary>Selects the index-th selectable row (an index into <see cref="_shown"/>).</summary>
    private void Select(int index)
    {
        if (_shown.Count == 0 || index < 0)
        {
            _list.SelectedIndex = -1;
            return;
        }
        index = Math.Min(index, _shown.Count - 1);
        int at = _rows.IndexOf(_shown[index]);
        _list.SelectedIndex = at;
        // Show the group's heading too when the first row of a group is selected.
        _list.ScrollIntoView(_list.Items[at > 0 && _rows[at - 1] is null ? at - 1 : at]);
    }

    /// <summary>Moves the selection by one enabled row; past either end wraps around, as in mini.pick.</summary>
    private void Move(int step)
    {
        if (_shown.Count == 0) return;
        int current = SelectedItem is { } item ? _shown.IndexOf(item) : -1;
        for (int n = 1; n <= _shown.Count; n++)
        {
            int next = (((current + step * n) % _shown.Count) + _shown.Count) % _shown.Count;
            if (_shown[next].Enabled)
            {
                Select(next);
                return;
            }
        }
    }

    private void OnQueryKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = IsDown(VirtualKey.Control), shift = IsDown(VirtualKey.Shift);
        switch (e.Key)
        {
            case VirtualKey.Down:
            case VirtualKey.N when ctrl:
            case VirtualKey.J when ctrl:
                Move(1);
                break;
            case VirtualKey.Up:
            case VirtualKey.P when ctrl:
            case VirtualKey.K when ctrl:
                Move(-1);
                break;
            case VirtualKey.Enter:
                if (SelectedItem is { Enabled: true } selected) Run(selected);
                break;
            case VirtualKey.Escape:
            case VirtualKey.O when ctrl && shift:
                CloseRequested?.Invoke();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private static bool IsDown(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void Run(PickerItem item)
    {
        CloseRequested?.Invoke();
        item.Run();
    }
}
