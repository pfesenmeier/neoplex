using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Neoplex.Core.Nvim;

namespace Neoplex.App;

/// <summary>
/// The Create… form from the + menu, shown in a dialog: pick where nvim runs
/// (Windows or a WSL container) and a folder. It opens with the last
/// destination and folder filled in.
/// </summary>
public sealed partial class ServerPopover : UserControl
{
    /// <summary>Enter in the folder box: start, the same as the dialog's Start button.</summary>
    public event Action? SubmitRequested;

    private readonly RecentServers _recent;
    private readonly Microsoft.UI.WindowId _window;
    private readonly string _home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    /// <summary>Folder listings already fetched, by container (empty for Windows) and folder.</summary>
    private readonly Dictionary<(string, string), List<string>?> _listings = [];
    private CancellationTokenSource? _completion;
    private bool _starting;

    /// <param name="preferredContainer">The container to offer when nothing recent says otherwise (from --container).</param>
    public ServerPopover(RecentServers recent, Microsoft.UI.WindowId window, string? preferredContainer)
    {
        _recent = recent;
        _window = window;
        InitializeComponent();

        // Until wslc answers, offer Windows and the containers named before.
        var known = recent.Items.Select(s => s.Container).OfType<string>()
            .Append(preferredContainer).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(n => new Wslc.ContainerInfo(n, Running: true));
        FillDestinations(Wslc.Executable is null ? [] : [.. known]);
        var last = recent.Items.FirstOrDefault();
        SelectDestination(last?.Container);
        FolderBox.Text = last?.Folder ?? "";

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
        if (Wslc.Executable is not null) LoadContainers();
    }

    // MARK: Destination

    private string? SelectedContainer => (Destination.SelectedItem as ComboBoxItem)?.Tag as string;

    private bool IsWindows => SelectedContainer is null;

    private char Separator => IsWindows ? '\\' : '/';

    /// <summary>Containers known to be running, so completion never starts a stopped one.</summary>
    private readonly HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);

    private void FillDestinations(List<Wslc.ContainerInfo> containers)
    {
        _running.Clear();
        _running.UnionWith(containers.Where(c => c.Running).Select(c => c.Name));
        Destination.Items.Clear();
        Destination.Items.Add(new ComboBoxItem { Content = Row("Windows", "nvim.exe"), Tag = null });
        foreach (var c in containers)
            Destination.Items.Add(new ComboBoxItem { Content = Row(c.Name, c.Running ? "WSL container" : "WSL container · stopped"), Tag = c.Name });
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

    private void SelectDestination(string? container)
    {
        var match = Destination.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(i => string.Equals(i.Tag as string, container, StringComparison.OrdinalIgnoreCase));
        Destination.SelectedItem = match ?? Destination.Items[0];
    }

    /// <summary>Lists every container, keeping the one selected.</summary>
    private async void LoadContainers()
    {
        List<Wslc.ContainerInfo> containers;
        try
        {
            containers = await Wslc.ListContainersAsync();
        }
        catch (Wslc.WslcException e)
        {
            Log.Write("listing containers failed: " + e.Message);
            return;
        }
        var selected = SelectedContainer;
        // A container that's gone stays selectable while it is selected, so the box doesn't jump.
        if (selected is not null && !containers.Any(c => c.Name.Equals(selected, StringComparison.OrdinalIgnoreCase)))
            containers.Add(new Wslc.ContainerInfo(selected, Running: false));
        _suppressDestinationChange = true;
        FillDestinations(containers);
        SelectDestination(selected);
        _suppressDestinationChange = false;
    }

    private bool _suppressDestinationChange;

    private void OnDestinationChanged()
    {
        if (_suppressDestinationChange || Destination.SelectedItem is null) return;
        // The folder last used there, if any: a Windows path means nothing in a container.
        var container = SelectedContainer;
        var last = _recent.Items.FirstOrDefault(s => string.Equals(s.Container, container, StringComparison.OrdinalIgnoreCase));
        SetFolderText(last?.Folder ?? "");
        FolderBox.ItemsSource = null;
        UpdateForDestination();
    }

    private void UpdateForDestination()
    {
        BrowseButton.Visibility = IsWindows ? Visibility.Visible : Visibility.Collapsed;
        FolderBox.PlaceholderText = IsWindows ? $"~  ({_home})" : "~  (the container user's home)";
        ClearError();
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var folder = FolderBox.Text.Trim();
        Summary.Text = $"nvim in {SelectedContainer ?? "Windows"} at {(folder.Length > 0 ? folder : "~")}";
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
        var container = SelectedContainer;
        try
        {
            await Task.Delay(120, cancel);
            var suggestions = await SuggestionsAsync(typed, container, cancel);
            if (cancel.IsCancellationRequested) return;
            FolderBox.ItemsSource = suggestions;
            FolderBox.IsSuggestionListOpen = suggestions.Count > 0;
        }
        catch (OperationCanceledException) { }
    }

    private async Task<List<string>> SuggestionsAsync(string typed, string? container, CancellationToken cancel)
    {
        bool windows = container is null;
        // ~ is listed as the home folder but shown as typed.
        string? home = windows ? _home : await HomeOfRunningAsync(container!);
        if (home is null) return [];
        var expanded = FolderPath.ExpandHome(typed == "~" ? "~" + Separator : typed, home, windows);
        if (FolderPath.SplitForCompletion(expanded, windows) is not var (parent, prefix)) return [];

        var key = (container ?? "", parent);
        if (!_listings.TryGetValue(key, out var listing))
        {
            listing = windows ? ListWindows(parent) : await Wslc.DirectoriesAsync(container!, parent, cancel);
            _listings[key] = listing;
        }
        if (listing is null) return [];

        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool showHidden = prefix.StartsWith('.');
        bool tilde = typed.StartsWith('~');
        return [.. listing
            .Where(p => FolderPath.Name(p) is var name && name.StartsWith(prefix, comparison) && (showHidden || !name.StartsWith('.')))
            .Select(p => tilde && p.StartsWith(home, comparison) ? "~" + p[home.TrimEnd('/', '\\').Length..] : p)
            .Take(60)];
    }

    private static List<string>? ListWindows(string parent)
    {
        try
        {
            return [.. new DirectoryInfo(parent).EnumerateDirectories()
                .Where(d => !d.Attributes.HasFlag(FileAttributes.Hidden) && !d.Attributes.HasFlag(FileAttributes.System))
                .Select(d => d.FullName)
                .Order(StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The container's home, without starting a stopped container just to complete a path.</summary>
    private async Task<string?> HomeOfRunningAsync(string container)
    {
        return _running.Contains(container) ? await Wslc.HomeAsync(container) : null;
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
            var container = SelectedContainer;
            var typed = FolderBox.Text.Trim();
            if (typed.Length == 0) typed = "~";
            if (container is null)
            {
                var folder = Environment.ExpandEnvironmentVariables(FolderPath.ExpandHome(typed.Trim('"'), _home, windows: true));
                if (!Path.IsPathFullyQualified(folder))
                {
                    ShowError("Give a full path, like C:\\src\\project, or one starting with ~.");
                    return null;
                }
                folder = Path.GetFullPath(folder);
                if (!Directory.Exists(folder))
                {
                    ShowError($"There is no folder {folder}.");
                    return null;
                }
                return new ServerSpec(null, FolderPath.NormalizeWindows(folder));
            }

            if (!typed.StartsWith('/') && !typed.StartsWith('~'))
            {
                ShowError("Give a full container path, like /src/project, or one starting with ~.");
                return null;
            }
            Summary.Text = $"Starting {container}…";
            // The container has to run to look at its folders; the server would start it anyway.
            await Wslc.EnsureRunningAsync(container);
            _running.Add(container);
            var home = await Wslc.HomeAsync(container);
            if (typed.StartsWith('~') && home is null)
            {
                ShowError($"Couldn't find the home folder in {container}.");
                return null;
            }
            var path = FolderPath.NormalizeUnix(FolderPath.ExpandHome(typed, home ?? "/", windows: false));
            if (await Wslc.DirectoriesAsync(container, path) is null)
            {
                ShowError($"There is no folder {path} in {container}.");
                return null;
            }
            return new ServerSpec(container, path);
        }
        catch (Wslc.WslcException e)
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
