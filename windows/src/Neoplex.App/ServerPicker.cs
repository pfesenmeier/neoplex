using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Neoplex.Core.Nvim;
using Fuzzy = Neoplex.Core.Model.Fuzzy;
using Grid = Microsoft.UI.Xaml.Controls.Grid;
using Windows.System;

namespace Neoplex.App;

/// <summary>One row of the server picker.</summary>
/// <param name="Text">What the row says, and most of what typing matches.</param>
/// <param name="Detail">Dimmed on the right: what kind of row it is (open, running, recent…).</param>
/// <param name="Run">What Enter or a click does. The picker has closed by then.</param>
/// <param name="Group">Section heading for related workspaces or actions.</param>
/// <param name="Enabled">False for a row that is shown but can't be run yet; it is dimmed and skipped by the selection.</param>
/// <param name="Host">Local host for the platform icon, if known.</param>
public sealed record PickerItem(string Text, string Detail, Action Run, string? ToolTip = null, string? Group = null, bool Enabled = true, HostId? Host = null);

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
        PlaceholderText = "Find a workspace",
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
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_query, "Find a workspace");

        _query.TextChanged += (_, _) => Refilter();
        _query.PreviewKeyDown += OnQueryKeyDown;
        _list.ItemClick += (_, e) =>
        {
            // WinUI can report the content grid instead of its ListViewItem container.
            if (e.ClickedItem is FrameworkElement { Tag: PickerItem { Enabled: true } item }) Run(item);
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

    /// <summary>Append discovery results without replacing a row under the pointer.</summary>
    public void AddServers(List<PickerItem> servers, string status)
    {
        SetStatus(status);
        if (servers.Count == 0) return;
        _items.AddRange(servers);
        Append(Matches(servers));
        if (SelectedItem is null) Select(FirstEnabled());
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
    private IEnumerable<PickerItem> Matches(List<PickerItem> items)
    {
        foreach (var group in items.GroupBy(i => i.Group))
        {
            var rows = group.ToList();
            foreach (var match in Fuzzy.Filter(_query.Text, rows, i => $"{i.Text} {i.Detail} {i.Group}"))
                yield return match;
        }
    }

    private void Refilter()
    {
        Render();
        Select(FirstEnabled());
    }

    /// <summary>Rebuilds the list from the matches, with a heading before each group.</summary>
    private void Render()
    {
        _shown.Clear();
        _list.Items.Clear();
        _rows.Clear();
        Append(Matches(_items));
    }

    private void Append(IEnumerable<PickerItem> items)
    {
        string? group = null;
        foreach (var item in items)
        {
            if (item.Group is { } g && g != group)
            {
                _list.Items.Add(Heading(g));
                _rows.Add(null);
            }
            group = item.Group;
            _shown.Add(item);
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

    private static Image? HostIcon(HostId? host)
    {
        var asset = host switch
        {
            HostId.OnWindows => "Windows",
            HostId.InWsl w when w.Distro.Equals("Ubuntu", StringComparison.OrdinalIgnoreCase)
                || w.Distro.StartsWith("Ubuntu-", StringComparison.OrdinalIgnoreCase) => "Ubuntu",
            _ => null,
        };
        if (asset is null) return null;

        var icon = new Image
        {
            Width = 16, Height = 16,
            Margin = new Thickness(0, 0, 8, 0),
            Source = new SvgImageSource(new Uri($"ms-appx:///Assets/{asset}.svg")),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(icon, asset);
        return icon;
    }

    private static ListViewItem Row(PickerItem item)
    {
        var grid = new Grid { Tag = item };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (HostIcon(item.Host) is { } icon) grid.Children.Add(icon);
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var label = new TextBlock { Text = item.Text, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        SetColumn(label, 1);
        grid.Children.Add(label);
        var detail = new TextBlock { Text = item.Detail, Margin = new Thickness(12, 0, 0, 0), Opacity = 0.6, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        SetColumn(detail, 2);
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
