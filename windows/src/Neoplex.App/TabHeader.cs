using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Neoplex.App;

/// <summary>
/// A server tab's header: the host, small and dimmed, when the server isn't
/// local, then the name (<c>ubuntu ▸ neoplex · w8-tabs</c>).
/// </summary>
public sealed partial class TabHeader : StackPanel
{
    private readonly TextBlock _host = new()
    {
        Opacity = 0.6,
        FontSize = 12,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 6, 0),
        Visibility = Visibility.Collapsed,
    };
    private readonly TextBlock _name = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
    };

    public TabHeader()
    {
        Orientation = Orientation.Horizontal;
        Children.Add(_host);
        Children.Add(_name);
    }

    public void Set(string? host, string name)
    {
        _host.Text = host is null ? "" : $"{host} ▸";
        _host.Visibility = host is null ? Visibility.Collapsed : Visibility.Visible;
        _name.Text = name;
    }
}
