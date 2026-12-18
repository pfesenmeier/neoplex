using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Neoplex.Core;
using Neoplex.Core.Nvim;

namespace Neoplex.App;

/// <summary>
/// The settings page. Each choice is saved as soon as it's made, and the
/// next new server uses it: no restart (docs/design/hosts.md, Settings).
/// </summary>
public sealed partial class SettingsPage : UserControl
{
    /// <summary>The back arrow or Esc.</summary>
    public event Action? CloseRequested;

    private AppSettings _settings = new();
    /// <summary>Set while the page fills its boxes, so that isn't taken as a choice.</summary>
    private bool _filling;
    private readonly FolderCompletion _completer = new();
    private CancellationTokenSource? _completion;
    /// <summary>The distro WSL was last set to, so switching to Windows and back keeps it.</summary>
    private string? _distro;

    public SettingsPage()
    {
        InitializeComponent();
        BackButton.Click += (_, _) => CloseRequested?.Invoke();
        HostBox.SelectionChanged += (_, _) => OnHostChanged();
        DistroBox.SelectionChanged += (_, _) => OnDistroChanged();
        NvimPathBox.LostFocus += (_, _) => SaveNvimPath();
        FolderBox.LostFocus += (_, _) => SaveFolder();
        FolderBox.TextChanged += (_, e) =>
        {
            if (e.Reason == AutoSuggestionBoxTextChangeReason.UserInput) RequestCompletion();
        };
        FolderBox.QuerySubmitted += (_, e) =>
        {
            if (e.ChosenSuggestion is string chosen) FolderBox.Text = chosen;
            SaveFolder();
        };
        var escape = new KeyboardAccelerator { Key = Windows.System.VirtualKey.Escape };
        escape.Invoked += (_, e) =>
        {
            e.Handled = true;
            CloseRequested?.Invoke();
        };
        KeyboardAccelerators.Add(escape);
    }

    private ServerSpec Spec => _settings.DefaultServer;

    /// <summary>Reads the saved settings into the page. Called each time it opens.</summary>
    public void Load()
    {
        _settings = AppSettings.Load();
        _distro = Spec.Host.WslDistro ?? _distro;
        _filling = true;
        WslItem.IsEnabled = Hosts.WslInstalled;
        HostBox.SelectedIndex = Spec.Host.IsWindows || !Hosts.WslInstalled ? 0 : 1;
        DistroBox.Items.Clear();
        if (_distro is { } saved)
        {
            DistroBox.Items.Add(saved);
            DistroBox.SelectedItem = saved;
        }
        NvimPathBox.Text = Spec.Nvim ?? "";
        FolderBox.Text = Spec.Folder;
        _filling = false;
        UpdateState();
        LoadDistros();
        BackButton.Focus(FocusState.Programmatic);
    }

    private async void LoadDistros()
    {
        if (!Hosts.WslInstalled)
        {
            DistroDetail.Text = "WSL is not installed (wsl --install).";
            DistroBox.PlaceholderText = "None";
            return;
        }
        var distros = (await Hosts.DistrosAsync()).Select(d => d.Distro).ToList();
        _filling = true;
        var selected = DistroBox.SelectedItem as string;
        DistroBox.Items.Clear();
        foreach (var d in distros) DistroBox.Items.Add(d);
        // A saved distro that's gone stays listed, so the choice doesn't change by itself.
        if (selected is not null && !distros.Contains(selected, StringComparer.OrdinalIgnoreCase)) DistroBox.Items.Add(selected);
        DistroBox.SelectedItem = selected is not null
            ? DistroBox.Items.OfType<string>().First(d => d.Equals(selected, StringComparison.OrdinalIgnoreCase))
            : null;
        DistroBox.PlaceholderText = distros.Count == 0 ? "No distributions" : "Pick one";
        _filling = false;
        UpdateState();
    }

    private void OnHostChanged()
    {
        if (_filling) return;
        HostId host;
        if (HostBox.SelectedIndex == 1)
        {
            // The first time WSL is picked, take the default distro (listed first).
            var distro = _distro ?? DistroBox.Items.OfType<string>().FirstOrDefault();
            if (distro is null)
            {
                UpdateState();
                return;
            }
            _distro = distro;
            _filling = true;
            DistroBox.SelectedItem = DistroBox.Items.OfType<string>().FirstOrDefault(d => d == distro);
            _filling = false;
            host = HostId.Wsl(distro);
        }
        else host = HostId.Windows;
        // A path and folder belong to the host they were written for.
        Save(Spec with { Host = host, Nvim = null, Folder = "" });
        _filling = true;
        NvimPathBox.Text = "";
        FolderBox.Text = "";
        _filling = false;
    }

    private void OnDistroChanged()
    {
        if (_filling || DistroBox.SelectedItem is not string distro) return;
        _distro = distro;
        if (!Spec.Host.IsWindows) Save(Spec with { Host = HostId.Wsl(distro) });
    }

    private void SaveNvimPath()
    {
        var path = NvimPathBox.Text.Trim().Trim('"');
        Save(Spec with { Nvim = path.Length == 0 ? null : path });
    }

    private void SaveFolder() => Save(Spec with { Folder = FolderBox.Text.Trim().Trim('"') });

    private void Save(ServerSpec spec)
    {
        if (spec == Spec) return;
        _settings = _settings with { DefaultServer = spec };
        if (!_settings.Save()) Log.Write("could not save " + AppSettings.DefaultPath);
        UpdateState();
    }

    /// <summary>The distro row only matters for WSL; the path box says what would be found.</summary>
    private async void UpdateState()
    {
        bool wsl = !Spec.Host.IsWindows;
        DistroCard.Visibility = wsl ? Visibility.Visible : Visibility.Collapsed;
        DistroBox.IsEnabled = Hosts.WslInstalled;
        FolderBox.PlaceholderText = wsl ? "~" : Environment.CurrentDirectory;
        var host = Hosts.Get(Spec.Host);
        NvimPathBox.PlaceholderText = "Finding…";
        var found = await host.FindNvimAsync();
        if (host.Id != Spec.Host) return;
        NvimPathBox.PlaceholderText = found is null ? $"No nvim found {(wsl ? "in " + host.Label : "on Windows")}" : $"Found automatically: {found}";
    }

    private async void RequestCompletion()
    {
        _completion?.Cancel();
        var cancel = (_completion = new CancellationTokenSource()).Token;
        var typed = FolderBox.Text;
        var host = Hosts.Get(Spec.Host);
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
}
