using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Neoplex.Core.Model;
using Neoplex.Core.MsgPack;

namespace Neoplex.App;

/// <summary>
/// The buffer tabs in the title bar: the shown server's listed buffers, from
/// <c>ext_tabline</c>, so nvim draws no tabline of its own. Clicking, closing
/// and + send commands to nvim, and the tabs follow nvim's next
/// <c>tabline_update</c>, so they never show a state nvim doesn't have.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>The tabs by buffer, reused so a tab keeps its place and look across updates.</summary>
    private readonly Dictionary<NvimHandle, TabViewItem> _bufferItems = [];
    /// <summary>Set while the window changes the tabs itself, so their selection events are ignored.</summary>
    private bool _syncingBuffers;

    private void SetUpBuffers()
    {
        Buffers.AddTabButtonClick += (_, _) =>
        {
            Selected?.NewBuffer();
            FocusSelectedSoon();
        };
        // The close button and a middle click.
        Buffers.TabCloseRequested += (_, e) =>
        {
            if (e.Tab.Tag is NvimHandle buffer) Selected?.CloseBuffer(buffer);
            FocusSelectedSoon();
        };
        Buffers.SelectionChanged += (_, _) =>
        {
            if (_syncingBuffers || Selected is not { } view) return;
            if (Buffers.SelectedItem is TabViewItem { Tag: NvimHandle buffer } && buffer != view.Tabline.CurrentBuffer)
                view.SelectBuffer(buffer);
            FocusSelectedSoon();
        };
    }

    private void FocusSelectedSoon()
    {
        if (Selected is { } view) DispatcherQueue.TryEnqueue(() => view.FocusInput());
    }

    private void OnTablineChanged(EditorView view)
    {
        if (view == Selected) ShowBuffers(view);
    }

    /// <summary>
    /// Makes the tabs match <paramref name="view"/>'s buffers, adding and
    /// removing only what changed, so WinUI animates an open or close rather
    /// than the whole strip. A current buffer that isn't listed (a help page,
    /// a starter screen) leaves no tab selected.
    /// </summary>
    private void ShowBuffers(EditorView view)
    {
        var tabline = view.Tabline;
        var buffers = tabline.Buffers ?? [];
        _syncingBuffers = true;
        try
        {
            var wanted = new List<TabViewItem>(buffers.Count);
            TabViewItem? current = null;
            foreach (var buffer in buffers)
            {
                if (!_bufferItems.TryGetValue(buffer.Handle, out var item))
                {
                    item = new TabViewItem
                    {
                        Tag = buffer.Handle,
                        IsClosable = true,
                        HeaderTemplate = (DataTemplate)Buffers.Resources["BufferLabel"],
                    };
                    _bufferItems[buffer.Handle] = item;
                }
                item.Header = buffer.ShortName.Length > 0 ? buffer.ShortName : "[No Name]";
                ToolTipService.SetToolTip(item, buffer.Name.Length > 0 ? buffer.Name : "[No Name]");
                wanted.Add(item);
                if (buffer.Handle == tabline.CurrentBuffer) current = item;
            }
            // Items of buffers that are gone, or of another server's buffers.
            var keep = buffers.Select(b => b.Handle).ToHashSet();
            foreach (var gone in _bufferItems.Keys.Where(h => !keep.Contains(h)).ToList())
                _bufferItems.Remove(gone);

            var items = Buffers.TabItems;
            for (int i = items.Count - 1; i >= 0; i--)
                if (items[i] is not TabViewItem { Tag: NvimHandle h } || !keep.Contains(h)) items.RemoveAt(i);
            for (int i = 0; i < wanted.Count; i++)
            {
                if (i < items.Count && ReferenceEquals(items[i], wanted[i])) continue;
                int at = items.IndexOf(wanted[i]);
                if (at >= 0) items.RemoveAt(at);
                items.Insert(i, wanted[i]);
            }
            Buffers.SelectedItem = current;
        }
        finally
        {
            _syncingBuffers = false;
        }
    }
}
