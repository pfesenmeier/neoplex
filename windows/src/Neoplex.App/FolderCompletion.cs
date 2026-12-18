using Neoplex.Core.Nvim;

namespace Neoplex.App;

/// <summary>
/// Folder completion and checking for a host, shared by the + dialog and the
/// settings page. Listings are kept per host and folder for as long as the
/// object lives, so typing doesn't ask the distro again.
/// </summary>
public sealed class FolderCompletion
{
    private readonly Dictionary<(HostId, string), List<string>?> _listings = [];

    /// <summary>The folders that complete what's typed, written the way it was typed (~ stays ~).</summary>
    public async Task<List<string>> SuggestionsAsync(INvimHost host, string typed, CancellationToken cancel)
    {
        bool windows = host.WindowsPaths;
        char separator = windows ? '\\' : '/';
        if (await host.HomeAsync() is not { } home) return [];
        var expanded = FolderPath.ExpandHome(typed == "~" ? "~" + separator : typed, home, windows);
        if (FolderPath.SplitForCompletion(expanded, windows) is not var (parent, prefix)) return [];

        var key = (host.Id, parent);
        if (!_listings.TryGetValue(key, out var listing))
        {
            listing = await host.DirectoriesAsync(parent, cancel);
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

    /// <summary>
    /// The typed folder written out in full for <paramref name="host"/>, or the
    /// reason it won't do. A Windows path typed for a distro becomes its
    /// /mnt path; ~ becomes the host's home.
    /// </summary>
    public static async Task<(string? Folder, string? Error)> ResolveAsync(INvimHost host, string typed)
    {
        typed = typed.Trim().Trim('"');
        if (typed.Length == 0) typed = "~";
        if (host.WindowsPaths)
        {
            var home = await host.HomeAsync() ?? "";
            var folder = Environment.ExpandEnvironmentVariables(FolderPath.ExpandHome(typed, home, windows: true));
            if (!Path.IsPathFullyQualified(folder)) return (null, "Give a full path, like C:\\src\\project, or one starting with ~.");
            folder = Path.GetFullPath(folder);
            if (!Directory.Exists(folder)) return (null, $"There is no folder {folder}.");
            return (FolderPath.NormalizeWindows(folder), null);
        }
        if (host.FromWindowsPath(typed) is not { } linux || !(linux.StartsWith('/') || linux.StartsWith('~')))
            return (null, "Give a full path, like ~/src/project or /home/me/src/project.");
        var distroHome = await host.HomeAsync();
        if (linux.StartsWith('~') && distroHome is null) return (null, $"Couldn't find the home folder in {host.Label}.");
        var path = FolderPath.NormalizeUnix(FolderPath.ExpandHome(linux, distroHome ?? "/", windows: false));
        if (await host.DirectoriesAsync(path) is null) return (null, $"There is no folder {path} in {host.Label}.");
        return (path, null);
    }
}
