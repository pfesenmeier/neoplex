using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Neoplex.Core.Model;
using Neoplex.Core.Redraw;
using Windows.UI;
using Grid = Microsoft.UI.Xaml.Controls.Grid;

namespace Neoplex.App;

/// <summary>
/// nvim's popup menu as a native flyout over the grid (<c>ext_popupmenu</c>,
/// M10a). nvim owns the menu: keys still go to nvim, which moves the
/// selection, and a click picks an item through nvim, so the flyout only
/// ever shows nvim's state.
/// </summary>
public sealed partial class EditorView
{
    /// <summary>The most items shown at once; more scroll.</summary>
    private const int PopupMenuMaxItems = 12;
    /// <summary>Space between columns, and at the menu's edges, in DIPs.</summary>
    private const double PopupMenuGap = 12;
    /// <summary>Extra height per item over a grid cell, so the items aren't cramped.</summary>
    private const double PopupMenuItemPadding = 6;

    /// <summary>The menu now on screen. UI thread only.</summary>
    private PopupMenu? _popupMenu;
    /// <summary>Set while the list's selection is being changed to match nvim's, so it isn't taken as the user's.</summary>
    private bool _syncingPopupSelection;

    private void InitPopupMenu()
    {
        PopupMenuList.ItemClick += (_, e) =>
        {
            int index = PopupMenuList.Items.IndexOf(e.ClickedItem);
            if (index >= 0) Client?.SelectPopupMenuItem(index, insert: true, finish: true);
            Input.Focus(FocusState.Programmatic);
        };
        PopupMenuList.SelectionChanged += (_, _) =>
        {
            // A click selects in the list before nvim hears of it; nvim's answer decides.
            if (!_syncingPopupSelection && _popupMenu is { } menu) SelectPopupItem(menu.Selected);
        };
    }

    /// <summary>Shows, moves, updates or hides the flyout to match the snapshot.</summary>
    private void UpdatePopupMenu(UiModel snapshot)
    {
        var menu = snapshot.PopupMenu;
        var old = _popupMenu;
        _popupMenu = menu;
        if (menu is null || menu.Items.Count == 0)
        {
            PopupMenuBorder.Visibility = Visibility.Collapsed;
            PopupInfoBorder.Visibility = Visibility.Collapsed;
            return;
        }
        // Only the selection changed: move it and leave the list alone.
        if (old is not null && ReferenceEquals(old.Items, menu.Items) && old.Row == menu.Row && old.Col == menu.Col)
        {
            SelectPopupItem(menu.Selected);
            ShowPopupInfo(snapshot, menu);
            return;
        }
        FillPopupMenu(snapshot, menu);
        SelectPopupItem(menu.Selected);
        ShowPopupInfo(snapshot, menu);
    }

    private void FillPopupMenu(UiModel snapshot, PopupMenu menu)
    {
        var m = _renderer.Metrics;
        var normal = PopupColors(snapshot, "Pmenu", "Normal");
        var selected = PopupColors(snapshot, "PmenuSel", "Visual");
        var kindColor = PopupColors(snapshot, "PmenuKind", "Pmenu").Fg;
        var extraColor = PopupColors(snapshot, "PmenuExtra", "Pmenu").Fg;

        // The list and its items take Pmenu's colors, and PmenuSel's when selected,
        // so the menu follows the colorscheme like the rest of the chrome.
        PopupMenuBorder.Background = new SolidColorBrush(normal.Bg);
        var resources = PopupMenuList.Resources;
        foreach (var key in new[] { "ListViewItemBackgroundSelected", "ListViewItemBackgroundSelectedPointerOver", "ListViewItemBackgroundSelectedPressed" })
            resources[key] = new SolidColorBrush(selected.Bg);
        foreach (var key in new[] { "ListViewItemForegroundSelected", "ListViewItemForegroundSelectedPointerOver", "ListViewItemForegroundSelectedPressed" })
            resources[key] = new SolidColorBrush(selected.Fg);
        resources["ListViewItemForeground"] = new SolidColorBrush(normal.Fg);
        resources["ListViewItemForegroundPointerOver"] = new SolidColorBrush(normal.Fg);

        // The grid's font, so code reads as it does in the buffer and columns line up by character count.
        var font = new FontFamily(string.Join(", ", _renderer.Families));
        double fontSize = (_renderer.Source.Font.Size ?? GridRenderer.DefaultSize) * 96 / 72;
        double itemHeight = m.CellHeight + PopupMenuItemPadding;
        double Width(Func<PopupMenuItem, string> part) => menu.Items.Max(i => part(i).Length) * m.CellWidth;
        double wordWidth = Width(i => i.Word), kindWidth = Width(i => i.Kind), menuWidth = Width(i => i.Menu);
        // Cut very long entries rather than letting the menu span the window.
        double maxColumn = Math.Max(m.CellWidth * 10, Canvas.ActualWidth / 2);
        wordWidth = Math.Min(wordWidth, maxColumn);
        menuWidth = Math.Min(menuWidth, maxColumn);

        PopupMenuList.Items.Clear();
        foreach (var item in menu.Items)
        {
            var row = new Grid { Height = itemHeight, ColumnSpacing = PopupMenuGap };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(wordWidth) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(kindWidth) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(menuWidth) });
            row.Children.Add(Cell(item.Word, 0, null, FontWeights.Normal));
            row.Children.Add(Cell(item.Kind, 1, kindColor, FontWeights.SemiBold));
            row.Children.Add(Cell(item.Menu, 2, extraColor, FontWeights.Normal, 0.75));
            PopupMenuList.Items.Add(row);
        }

        TextBlock Cell(string text, int column, Color? color, Windows.UI.Text.FontWeight weight, double opacity = 1)
        {
            var block = new TextBlock
            {
                Text = text,
                FontFamily = font,
                FontSize = fontSize,
                FontWeight = weight,
                Opacity = opacity,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            };
            // Colored text that isn't the selected item's; selection colors come from the item.
            if (color is { } c && c != normal.Fg) block.Foreground = new SolidColorBrush(c);
            Grid.SetColumn(block, column);
            return block;
        }

        // Columns, their gaps, the item padding and the border.
        int usedColumns = 1 + (kindWidth > 0 ? 1 : 0) + (menuWidth > 0 ? 1 : 0);
        double width = wordWidth + kindWidth + menuWidth + PopupMenuGap * (usedColumns - 1) + 16 + 2;
        double height = Math.Min(menu.Items.Count, PopupMenuMaxItems) * itemHeight + 4 + 2;
        // The word starts where the completed word starts in the grid, or in the
        // command line box for the wildmenu (grid -1).
        // With ext_multigrid, row and col are in the window's grid; the menu is placed on grid 1.
        var origin = menu.Grid > 1 && snapshot.Origin(menu.Grid) is { } o ? o : (Row: 0, Col: 0);
        double anchorX = GridRenderer.Padding + (origin.Col + menu.Col) * m.CellWidth - 9;
        double anchorTop = GridRenderer.Padding + (origin.Row + menu.Row) * m.CellHeight;
        double anchorBottom = anchorTop + m.CellHeight;
        var cmdline = menu.Grid == -1 ? CmdlineAnchor(menu.Col) : null;
        bool onCmdline = cmdline is not null;
        if (cmdline is { } anchor) (anchorX, anchorTop, anchorBottom) = anchor;
        var (left, top, shown) = PopupMenu.Place(anchorX, anchorTop, anchorBottom,
            width, height, Canvas.ActualWidth, Canvas.ActualHeight);

        PopupMenuBorder.Width = width;
        PopupMenuBorder.Height = shown;
        PopupMenuBorder.Margin = new Thickness(left, top, 0, 0);
        PopupMenuBorder.Visibility = Visibility.Visible;

        // nvim needs the page size for <PageUp>/<PageDown>, and where the menu is for its info float.
        int visible = Math.Max(1, (int)((shown - 6) / itemHeight));
        Client?.SetPopupMenuHeight(visible);
        // Bounds are in grid cells, which the command line box is not on.
        if (!onCmdline)
            Client?.SetPopupMenuBounds(width / m.CellWidth, shown / m.CellHeight,
                (top - GridRenderer.Padding) / m.CellHeight, (left - GridRenderer.Padding) / m.CellWidth);
    }

    private void SelectPopupItem(int index)
    {
        _syncingPopupSelection = true;
        try
        {
            bool inRange = index >= 0 && index < PopupMenuList.Items.Count;
            PopupMenuList.SelectedIndex = inRange ? index : -1;
            if (inRange) PopupMenuList.ScrollIntoView(PopupMenuList.Items[index]);
        }
        finally
        {
            _syncingPopupSelection = false;
        }
    }

    /// <summary>The selected item's 'info' text, to the right of the menu, or to its left when there's no room.</summary>
    private void ShowPopupInfo(UiModel snapshot, PopupMenu menu)
    {
        if (menu.SelectedItem is not { Info.Length: > 0 } item)
        {
            PopupInfoBorder.Visibility = Visibility.Collapsed;
            return;
        }
        var colors = PopupColors(snapshot, "Pmenu", "Normal");
        PopupInfoBorder.Background = new SolidColorBrush(colors.Bg);
        PopupInfo.Foreground = new SolidColorBrush(colors.Fg);
        PopupInfo.Text = item.Info.TrimEnd();
        PopupInfo.FontSize = (_renderer.Source.Font.Size ?? GridRenderer.DefaultSize) * 96 / 72;
        PopupInfoBorder.Visibility = Visibility.Visible;

        var menuMargin = PopupMenuBorder.Margin;
        double menuRight = menuMargin.Left + PopupMenuBorder.Width + 4;
        PopupInfoBorder.Measure(new Windows.Foundation.Size(PopupInfoBorder.MaxWidth, Canvas.ActualHeight));
        double infoWidth = PopupInfoBorder.DesiredSize.Width;
        double left = menuRight + infoWidth <= Canvas.ActualWidth ? menuRight : Math.Max(0, menuMargin.Left - 4 - infoWidth);
        PopupInfoBorder.Margin = new Thickness(left, menuMargin.Top, 0, 0);
    }

    /// <summary>A highlight group's colors, from <paramref name="fallback"/> when the colorscheme doesn't set it.</summary>
    private static (Color Fg, Color Bg) PopupColors(UiModel snapshot, string group, string fallback)
    {
        var d = snapshot.DefaultColors;
        HighlightAttributes? Find(string name) =>
            snapshot.HighlightGroups.TryGetValue(name, out var id) && id > 0 ? snapshot.Attributes(id) : null;
        var a = Find(group) ?? Find(fallback) ?? HighlightAttributes.Empty;
        uint fg = a.Foreground ?? d.Foreground, bg = a.Background ?? d.Background;
        if (a.Reverse) (fg, bg) = (bg, fg);
        return (GridRenderer.ToColor(fg), GridRenderer.ToColor(bg));
    }
}
