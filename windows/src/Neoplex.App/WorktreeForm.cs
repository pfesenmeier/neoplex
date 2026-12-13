using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Neoplex.Core.Nvim;

namespace Neoplex.App;

/// <summary>
/// The New worktree (git) or New workspace (jj) form: a name, the base
/// revision, the folder, and the exact command it will run
/// (docs/design/server-identity-and-restore.md, The New worktree dialog).
/// </summary>
public sealed partial class WorktreeForm : StackPanel
{
    private readonly ServerIdentity _identity;
    private readonly string _vcs;
    private readonly HashSet<string> _branches;
    private readonly TextBox _name;
    private readonly TextBox _revision;
    private readonly TextBlock _branchNote;
    private readonly TextBox _location;
    private readonly TextBlock _preview;
    private readonly InfoBar _error;
    private readonly ProgressBar _progress;
    /// <summary>The location box still follows the name; typing in it stops that.</summary>
    private bool _locationFollowsName = true;
    private bool _settingLocation;

    /// <summary>Enter in a box: create.</summary>
    public event Action? SubmitRequested;

    /// <param name="branches">git's local branches, to tell an existing branch from a new one; empty for jj.</param>
    public WorktreeForm(ServerIdentity identity, IEnumerable<string> branches)
    {
        _identity = identity;
        _vcs = identity.Vcs ?? "git";
        _branches = new HashSet<string>(branches, StringComparer.Ordinal);
        Spacing = 12;
        MinWidth = 460;
        bool jj = _vcs == "jj";

        _name = new TextBox
        {
            Header = jj ? "Workspace name" : "Branch",
            PlaceholderText = jj ? "a name for the workspace" : "a new or existing branch",
        };
        _revision = new TextBox
        {
            Header = jj ? "Revision" : "From",
            Text = jj ? "@" : "HEAD",
        };
        _branchNote = new TextBlock { Opacity = 0.7, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _location = new TextBox { Header = "Folder" };
        _preview = new TextBlock
        {
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Opacity = 0.8,
        };
        _error = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
        _progress = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };

        Children.Add(new TextBlock
        {
            Text = $"In {identity.Repo ?? FolderPath.Name(identity.Root ?? identity.Cwd)}, from {identity.Name}",
            Opacity = 0.7,
        });
        Children.Add(_name);
        Children.Add(_revision);
        if (!jj) Children.Add(_branchNote);
        Children.Add(_location);
        Children.Add(new TextBlock { Text = "Runs", FontSize = 12, Opacity = 0.7, Margin = new Thickness(0, 0, 0, -8) });
        Children.Add(_preview);
        Children.Add(_progress);
        Children.Add(_error);

        _name.TextChanged += (_, _) => Update();
        _revision.TextChanged += (_, _) => Update();
        _location.TextChanged += (_, _) =>
        {
            if (!_settingLocation) _locationFollowsName = false;
            Update();
        };
        foreach (var box in new[] { _name, _revision, _location })
            box.KeyDown += (_, e) =>
            {
                if (e.Key != Windows.System.VirtualKey.Enter) return;
                e.Handled = true;
                SubmitRequested?.Invoke();
            };
        Loaded += (_, _) => _name.Focus(FocusState.Programmatic);
        Update();
    }

    public string EnteredName => _name.Text.Trim();

    /// <summary>The folder the new worktree goes in, in the server's own path style.</summary>
    public string Location => _location.Text.Trim();

    private bool BranchExists => _vcs == "git" && _branches.Contains(EnteredName);

    /// <summary>The command for what is typed now, or null when the name or folder is missing.</summary>
    public IReadOnlyList<string>? Command =>
        EnteredName.Length == 0 || Location.Length == 0
            ? null
            : Worktrees.AddCommand(_vcs, EnteredName, Location, _revision.Text.Trim() is { Length: > 0 } r ? r : (_vcs == "jj" ? "@" : "HEAD"), BranchExists);

    private void Update()
    {
        if (_locationFollowsName)
        {
            _settingLocation = true;
            _location.Text = EnteredName.Length > 0 ? Worktrees.DefaultPath(_identity, EnteredName) : "";
            _settingLocation = false;
        }
        if (_vcs == "git")
        {
            // An existing branch is checked out as it is, so there is no base to pick.
            _revision.IsEnabled = !BranchExists;
            _branchNote.Text = EnteredName.Length == 0 ? ""
                : BranchExists ? $"Checks out the existing branch {EnteredName}." : $"Makes a new branch {EnteredName}.";
        }
        _preview.Text = Command is { } command ? Worktrees.Display(command) : "";
        _error.IsOpen = false;
    }

    /// <summary>While the command runs: the progress bar shows and the boxes are locked.</summary>
    public void SetBusy(bool busy)
    {
        _progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        _name.IsEnabled = _location.IsEnabled = !busy;
        _revision.IsEnabled = !busy && !BranchExists;
    }

    public void ShowError(string message)
    {
        _error.Title = $"Couldn't create the {Worktrees.Noun(_vcs)}";
        _error.Message = message;
        _error.IsOpen = true;
    }
}
