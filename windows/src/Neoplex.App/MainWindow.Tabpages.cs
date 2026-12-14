using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Neoplex.Core.Model;
using Neoplex.Core.MsgPack;

namespace Neoplex.App;

/// <summary>
/// The tabpage strip over the editing surface: the selected server's
/// tabpages from <c>ext_tabline</c> (M11). Clicking, closing, + and dragging
/// send commands to nvim, and the strip follows nvim's next
/// <c>tabline_update</c>, so it never shows a state nvim doesn't have.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>The strip's items by tabpage, reused so a tab keeps its place and look across updates.</summary>
    private readonly Dictionary<NvimHandle, TabViewItem> _tabpageItems = [];
    /// <summary>Set while the window changes the strip itself, so its selection events are ignored.</summary>
    private bool _syncingTabpages;

    private void SetUpTabpages()
    {
        Tabpages.AddTabButtonClick += (_, _) =>
        {
            Selected?.NewTabpage();
            FocusSelectedSoon();
        };
        // The close button and a middle click.
        Tabpages.TabCloseRequested += (_, e) =>
        {
            if (e.Tab.Tag is NvimHandle tab) Selected?.CloseTabpage(tab);
            FocusSelectedSoon();
        };
        Tabpages.SelectionChanged += (_, _) =>
        {
            if (_syncingTabpages || Selected is not { } view) return;
            if (Tabpages.SelectedItem is TabViewItem { Tag: NvimHandle tab } && tab != view.Tabline.Current)
                view.SelectTabpage(tab);
            FocusSelectedSoon();
        };
        Tabpages.TabDragCompleted += (_, e) =>
        {
            if (Selected is { } view && e.Tab is TabViewItem { Tag: NvimHandle tab })
            {
                int from = IndexOf(view.Tabline, tab);
                int to = Tabpages.TabItems.IndexOf(e.Tab);
                if (from >= 0 && to >= 0) view.MoveTabpage(tab, from, to);
                // Put the strip back as nvim has it; the move's update corrects it.
                ShowTabpages(view);
            }
            FocusSelectedSoon();
        };
    }

    private static int IndexOf(Tabline tabline, NvimHandle tab)
    {
        for (int i = 0; i < tabline.Tabs.Count; i++)
            if (tabline.Tabs[i].Handle == tab) return i;
        return -1;
    }

    private void FocusSelectedSoon()
    {
        if (Selected is { } view) DispatcherQueue.TryEnqueue(() => view.FocusInput());
    }

    private void OnTablineChanged(EditorView view)
    {
        if (view == _selected) ShowTabpages(view);
    }

    /// <summary>
    /// Makes the strip match <paramref name="view"/>'s tabpages, moving only
    /// what changed, so WinUI's transitions animate an open, close or move
    /// rather than the whole strip.
    /// </summary>
    private void ShowTabpages(EditorView view)
    {
        var tabline = view.Tabline;
        _syncingTabpages = true;
        try
        {
            var wanted = new List<TabViewItem>(tabline.Tabs.Count);
            var keep = new HashSet<NvimHandle>();
            foreach (var tab in tabline.Tabs)
            {
                if (!_tabpageItems.TryGetValue(tab.Handle, out var item))
                {
                    item = new TabViewItem { Tag = tab.Handle, IsClosable = true };
                    _tabpageItems[tab.Handle] = item;
                }
                item.Header = tab.ShortName.Length > 0 ? tab.ShortName : "[No Name]";
                ToolTipService.SetToolTip(item, tab.Name.Length > 0 ? tab.Name : "[No Name]");
                wanted.Add(item);
                keep.Add(tab.Handle);
            }
            // Items of tabs that are gone, or of another server's tabs.
            foreach (var gone in _tabpageItems.Keys.Where(h => !keep.Contains(h)).ToList())
                _tabpageItems.Remove(gone);

            var items = Tabpages.TabItems;
            for (int i = items.Count - 1; i >= 0; i--)
                if (items[i] is not TabViewItem { Tag: NvimHandle h } || !keep.Contains(h)) items.RemoveAt(i);
            for (int i = 0; i < wanted.Count; i++)
            {
                if (i < items.Count && ReferenceEquals(items[i], wanted[i])) continue;
                int at = items.IndexOf(wanted[i]);
                if (at >= 0) items.RemoveAt(at);
                items.Insert(i, wanted[i]);
            }

            int current = tabline.CurrentIndex;
            Tabpages.SelectedItem = current >= 0 ? wanted[current] : null;
        }
        finally
        {
            _syncingTabpages = false;
        }
        ApplyTabpagesVisibility();
    }

    /// <summary>Follows nvim's 'showtabline': 0 never, 1 with more than one tabpage, 2 always. Hidden with the chrome.</summary>
    private void ApplyTabpagesVisibility()
    {
        bool show = !_chromeHidden && Selected is { } view && view.Tabline.Tabs.Count > 0 && view.ShowTabline switch
        {
            0 => false,
            1 => view.Tabline.Tabs.Count > 1,
            _ => true,
        };
        Tabpages.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }
}
