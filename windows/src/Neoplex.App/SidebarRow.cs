using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Neoplex.App;

/// <summary>
/// One server in the sidebar (docs/design/sidebar.md, Row anatomy): the
/// workspace label, the ref as a dim chip, and a close button that shows on
/// hover or when the row is selected.
/// </summary>
public sealed partial class SidebarRow : Grid
{
    private readonly TextBlock _name = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        TextWrapping = TextWrapping.NoWrap,
    };
    private readonly TextBlock _ref = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        FontSize = 12,
        Margin = new Thickness(8, 0, 0, 0),
        MaxWidth = 96,
        TextTrimming = TextTrimming.CharacterEllipsis,
        TextWrapping = TextWrapping.NoWrap,
    };
    private readonly Button _close = new()
    {
        Content = new FontIcon { Glyph = "", FontSize = 10 }, // Cancel
        Width = 24,
        Height = 24,
        Padding = new Thickness(0),
        Margin = new Thickness(4, 0, -6, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        BorderThickness = new Thickness(0),
        Opacity = 0,
        IsTabStop = false,
    };
    private bool _hovered;
    private bool _selected;

    public EditorView View { get; }

    public SidebarRow(EditorView view, Action<EditorView> close)
    {
        View = view;
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _ref.SetValue(TextBlock.ForegroundProperty, Application.Current.Resources["TextFillColorSecondaryBrush"]);
        SetColumn(_ref, 1);
        SetColumn(_close, 2);
        Children.Add(_name);
        Children.Add(_ref);
        Children.Add(_close);
        ToolTipService.SetToolTip(_close, "Close");
        AutomationProperties.SetName(_close, "Close");
        _close.Click += (_, _) => close(View);
    }

    /// <param name="name">The row's label: the worktree or workspace, or the folder outside a repo.</param>
    /// <param name="refName">The branch or short sha, or null to show no chip.</param>
    public void Set(string name, string? refName)
    {
        _name.Text = name;
        _ref.Text = refName ?? "";
        _ref.Visibility = refName is null ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(this, refName is null ? name : $"{name}, {refName}");
    }

    public void SetHovered(bool hovered)
    {
        _hovered = hovered;
        UpdateClose();
    }

    public void SetSelected(bool selected)
    {
        _selected = selected;
        UpdateClose();
    }

    private void UpdateClose() => _close.Opacity = _hovered || _selected ? 1 : 0;
}
