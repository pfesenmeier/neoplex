using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Neoplex.Core.Nvim;

namespace Neoplex.App;

/// <summary>
/// The Create… form from the server menu, shown in a dialog: pick where nvim
/// runs (Windows or a WSL distro) and a folder. It opens with the last
/// destination and folder filled in, or the settings' default.
/// </summary>
public sealed partial class ServerPopover : UserControl
{
    /// <summary>Enter in the folder box: start, the same as the dialog's Start button.</summary>
    public event Action? SubmitRequested;

    private readonly RecentServers _recent;
    private readonly Microsoft.UI.WindowId _window;
    private readonly FolderCompletion _completer = new();
    private readonly Neoplex.Core.AppSettings _settings = Neoplex.Core.AppSettings.Load();
    private CancellationTokenSource? _completion;
    private bool _starting;

    public ServerPopover(RecentServers recent, Microsoft.UI.WindowId window)
    {
        _recent = recent;
        _window = window;
        InitializeComponent();

        // Until wsl.exe answers, offer Windows and the hosts named before.
        var last = recent.Items.FirstOrDefault();
        var start = last?.Host ?? _settings.DefaultServer.Host;
        FillDestinations([HostId.Windows, .. recent.Items.Select(r => r.Host), _settings.DefaultServer.Host]);
        SelectDestination(start);
        FolderBox.Text = last?.Folder ?? _settings.DefaultServer.Folder;

        Destination.SelectionChanged += (_, _) => OnDestinationChanged();
        FolderBox.TextChanged += (_, e) =>
        {
            ClearError();
            UpdateSummary();
            if (e.Reason == AutoSuggestionBoxTextChangeReason.UserInput) RequestCompletion();
        };
        FolderBox.QuerySubmitted += (_, e) =>
        {
            if (e.ChosenSuggestion is string chosen)
            {
                // Picking a folder goes into it, to pick the next one or press Enter.
                SetFolderText(chosen + Separator);
                RequestCompletion();
            }
            else SubmitRequested?.Invoke();
        };
        BrowseButton.Click += (_, _) => Browse();
        Loaded += (_, _) =>
        {
            FolderBox.Focus(FocusState.Programmatic);
            if (InnerTextBox() is { } box) box.SelectAll();
        };

        UpdateForDestination();
        if (Hosts.WslInstalled) LoadDistros();
    }

    // MARK: Destination

    private HostId SelectedHost => (Destination.SelectedItem as ComboBoxItem)?.Tag as HostId ?? HostId.Windows;

    private INvimHost Host => Hosts.Get(SelectedHost);

    private bool IsWindows => SelectedHost.IsWindows;

    private char Separator => IsWindows ? '\\' : '/';

    private void FillDestinations(IEnumerable<HostId> hosts)
    {
        Destination.Items.Clear();
        foreach (var host in hosts.Distinct())
            Destination.Items.Add(new ComboBoxItem
            {
                Content = Row(host.Label, host.IsWindows ? "nvim.exe" : "WSL"),
                Tag = host,
            });
    }

    private static Grid Row(string name, string detail)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis });
        var right = new TextBlock { Text = detail, Opacity = 0.6, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }

    private void SelectDestination(HostId host)
    {
        var match = Destination.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, host));
        Destination.SelectedItem = match ?? Destination.Items[0];
    }

    /// <summary>Lists every installed distro, keeping the one selected.</summary>
    private async void LoadDistros()
    {
        var distros = await Hosts.DistrosAsync();
        var selected = SelectedHost;
        _suppressDestinationChange = true;
        // A distro that's gone stays selectable while it is selected, so the box doesn't jump.
        FillDestinations([HostId.Windows, .. distros.Select(d => d.Id), selected]);
        SelectDestination(selected);
        _suppressDestinationChange = false;
    }

    private bool _suppressDestinationChange;

    private void OnDestinationChanged()
    {
        if (_suppressDestinationChange || Destination.SelectedItem is null) return;
        // The folder last used there, if any: a Windows path means little in a distro.
        var host = SelectedHost;
        var last = _recent.Items.FirstOrDefault(s => s.Host == host)?.Folder
            ?? (host == _settings.DefaultServer.Host ? _settings.DefaultServer.Folder : "");
        SetFolderText(last);
        FolderBox.ItemsSource = null;
        UpdateForDestination();
    }

    private void UpdateForDestination()
    {
        BrowseButton.Visibility = IsWindows ? Visibility.Visible : Visibility.Collapsed;
        FolderBox.PlaceholderText = IsWindows
            ? $"~  ({Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)})"
            : $"~  (your home in {SelectedHost.Label})";
        ClearError();
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var folder = FolderBox.Text.Trim();
        Summary.Text = $"nvim {(IsWindows ? "on" : "in")} {SelectedHost.Label} at {(folder.Length > 0 ? folder : "~")}";
        ToolTipService.SetToolTip(Summary, Summary.Text);
    }

    // MARK: Folder
    private void SetFolderText(string text)
    {
        FolderBox.Text = text;
        // Keep typing at the end, after the separator just added.
        if (InnerTextBox() is { } box) box.SelectionStart = text.Length;
    }

    private TextBox? InnerTextBox() => FindChild<TextBox>(FolderBox);

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) return found;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    private async void Browse()
    {
        string? path = null;
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(_window);
            var result = await picker.PickSingleFolderAsync();
            path = result?.Path;
        }
        catch (Exception e)
        {
            Log.Write("folder picker failed: " + e.Message);
        }
        if (path is not null) SetFolderText(path);
    }

    /// <summary>Lists the folders that match what's typed, after a short pause in typing.</summary>
    private async void RequestCompletion()
    {
        _completion?.Cancel();
        var cancel = (_completion = new CancellationTokenSource()).Token;
        var typed = FolderBox.Text;
        var host = Host;
        try
        {
            await Task.Delay(120, cancel);
            var suggestions = await _completer.SuggestionsAsync(host, typed, cancel);
            if (cancel.IsCancellationRequested) return;
            FolderBox.ItemsSource = suggestions;
            FolderBox.IsSuggestionListOpen = suggestions.Count > 0;
        }
        catch (OperationCanceledException) { }
    }

    private void ShowError(string message)
    {
        FolderError.Text = message;
        FolderError.Visibility = Visibility.Visible;
    }

    private void ClearError() => FolderError.Visibility = Visibility.Collapsed;

    // MARK: Start

    /// <summary>
    /// Writes the folder out in full and checks it's there. Null when it
    /// isn't, with the reason shown under the folder box.
    /// </summary>
    public async Task<ServerSpec?> ResolveAsync()
    {
        if (_starting) return null;
        _starting = true;
        try
        {
            var host = Host;
            if (!host.Id.IsWindows) Summary.Text = $"Looking in {host.Label}…";
            var (folder, error) = await FolderCompletion.ResolveAsync(host, FolderBox.Text);
            if (folder is null)
            {
                ShowError(error ?? "That folder won't do.");
                return null;
            }
            // The settings' nvim goes with their host only.
            var nvim = host.Id == _settings.DefaultServer.Host ? _settings.DefaultServer.Nvim : null;
            return new ServerSpec(host.Id, folder, nvim);
        }
        catch (HostException e)
        {
            ShowError(e.Message);
            return null;
        }
        finally
        {
            _starting = false;
            UpdateSummary();
        }
    }
}
