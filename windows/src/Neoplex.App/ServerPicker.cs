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
/// <param name="Detail">Dimmed on the right: what kind of row it is, or where the server runs.</param>
/// <param name="Run">What Enter or a click does. The picker has closed by then.</param>
public sealed record PickerItem(string Text, string Detail, Action Run, string? ToolTip = null);

/// <summary>
/// The server picker, in the pane that slides in over the editor. It works
/// like mini.pick: typing narrows the rows, Up and Down (or Ctrl+N and
/// Ctrl+P) move the selection, Enter runs the selected row and Escape closes.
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
    private List<PickerItem> _shown = [];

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

        _query.TextChanged += (_, _) => Refilter(keepSelection: false);
        _query.PreviewKeyDown += OnQueryKeyDown;
        _list.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is ListViewItem { Tag: PickerItem item }) Run(item);
        };
    }

    /// <summary>Empties the query and the rows, for a fresh open.</summary>
    public void Reset(IEnumerable<PickerItem> items, string status)
    {
        _items = [.. items];
        _query.Text = "";
        Refilter(keepSelection: false);
        SetStatus(status);
    }

    /// <summary>Replaces the rows, as when the running servers come in, keeping what's typed and selected.</summary>
    public void SetItems(IEnumerable<PickerItem> items, string status)
    {
        _items = [.. items];
        Refilter(keepSelection: true);
        SetStatus(status);
    }

    public void FocusQuery() => _query.Focus(FocusState.Programmatic);

    private void SetStatus(string status)
    {
        _status.Text = status;
        _status.Visibility = status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Refilter(bool keepSelection)
    {
        var selected = keepSelection && _list.SelectedIndex >= 0 && _list.SelectedIndex < _shown.Count ? _shown[_list.SelectedIndex] : null;
        _shown = Fuzzy.Filter(_query.Text, _items, i => i.Text + " " + i.Detail);
        _list.Items.Clear();
        foreach (var item in _shown) _list.Items.Add(Row(item));
        // The same row stays selected when it's still there; otherwise the best match.
        int index = selected is null ? -1 : _shown.FindIndex(i => i.Text == selected.Text && i.Detail == selected.Detail);
        Select(index >= 0 ? index : 0);
    }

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
        if (item.ToolTip is { } tip) ToolTipService.SetToolTip(row, tip);
        return row;
    }

    private void Select(int index)
    {
        if (_shown.Count == 0)
        {
            _list.SelectedIndex = -1;
            return;
        }
        // Moving past either end wraps around, as in mini.pick.
        index = ((index % _shown.Count) + _shown.Count) % _shown.Count;
        _list.SelectedIndex = index;
        _list.ScrollIntoView(_list.Items[index]);
    }

    private void OnQueryKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = IsDown(VirtualKey.Control), shift = IsDown(VirtualKey.Shift);
        switch (e.Key)
        {
            case VirtualKey.Down:
            case VirtualKey.N when ctrl:
            case VirtualKey.J when ctrl:
                Select(_list.SelectedIndex + 1);
                break;
            case VirtualKey.Up:
            case VirtualKey.P when ctrl:
            case VirtualKey.K when ctrl:
                Select(_list.SelectedIndex - 1);
                break;
            case VirtualKey.Enter:
                if (_list.SelectedIndex >= 0 && _list.SelectedIndex < _shown.Count) Run(_shown[_list.SelectedIndex]);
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
