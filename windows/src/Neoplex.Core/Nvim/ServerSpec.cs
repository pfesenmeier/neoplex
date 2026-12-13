using System.Text.Json;
using System.Text.Json.Serialization;

namespace Neoplex.Core.Nvim;

/// <summary>
/// Where to start a server: on Windows, or in a WSL container, and in which
/// folder (docs/design/server-identity-and-restore.md, Groundwork).
/// </summary>
/// <param name="Container">The WSL container, or null for Windows.</param>
/// <param name="Folder">In the destination's own path style: <c>C:\src\x</c> on Windows, <c>/src/x</c> in a container.</param>
public sealed record ServerSpec(string? Container, string Folder)
{
    [JsonIgnore]
    public bool IsLocal => Container is null;

    /// <summary>Windows paths ignore case and slash direction; container paths are compared as they are.</summary>
    public bool SameAs(ServerSpec other) =>
        string.Equals(Container, other.Container, StringComparison.OrdinalIgnoreCase)
        && (IsLocal
            ? string.Equals(FolderPath.NormalizeWindows(Folder), FolderPath.NormalizeWindows(other.Folder), StringComparison.OrdinalIgnoreCase)
            : FolderPath.NormalizeUnix(Folder) == FolderPath.NormalizeUnix(other.Folder));
}

/// <summary>Path handling for the folder box, for Windows and container paths alike.</summary>
public static class FolderPath
{
    public static string NormalizeWindows(string path)
    {
        var p = path.Replace('/', '\\');
        return p.Length > 3 ? p.TrimEnd('\\') : p;
    }

    public static string NormalizeUnix(string path) => path.Length > 1 ? path.TrimEnd('/') : path;

    /// <summary>
    /// Replaces a leading <c>~</c> with <paramref name="home"/>. Only <c>~</c>
    /// alone or followed by a separator; <c>~user</c> is left as it is.
    /// </summary>
    public static string ExpandHome(string path, string home, bool windows)
    {
        if (path == "~") return home;
        if (path.StartsWith("~/") || windows && path.StartsWith("~\\"))
            return home.TrimEnd('/', '\\') + (windows ? "\\" : "/") + path[2..];
        return path;
    }

    /// <summary>
    /// Splits what's typed into the folder to list and the start of the name
    /// to match: <c>/src/neo</c> is <c>/src/</c> and <c>neo</c>, <c>/src/</c>
    /// is <c>/src/</c> and nothing. Null when there is no folder to list yet.
    /// </summary>
    public static (string Parent, string Prefix)? SplitForCompletion(string text, bool windows)
    {
        int cut = windows ? text.LastIndexOfAny(['\\', '/']) : text.LastIndexOf('/');
        if (cut < 0) return null;
        return (text[..(cut + 1)], text[(cut + 1)..]);
    }

    /// <summary>The last folder name of a path, for short labels: <c>/src/neoplex</c> is <c>neoplex</c>.</summary>
    public static string Name(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        if (trimmed.Length == 0) return path;
        int cut = trimmed.LastIndexOfAny(['/', '\\']);
        var name = cut < 0 ? trimmed : trimmed[(cut + 1)..];
        return name.Length > 0 ? name : path;
    }
}

/// <summary>
/// The servers started from the + popover, most recent first, so the
/// popover opens with the last destination and offers recent folders. Kept in
/// <c>%LOCALAPPDATA%\Neoplex\recent.json</c>.
/// </summary>
public sealed class RecentServers
{
    public const int Limit = 20;

    private readonly string? _path;
    private List<ServerSpec> _items;

    public RecentServers(string? path, IEnumerable<ServerSpec>? items = null)
    {
        _path = path;
        _items = [.. (items ?? []).Take(Limit)];
    }

    public IReadOnlyList<ServerSpec> Items => _items;

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Neoplex", "recent.json");

    /// <summary>Reads the file; a missing or broken file is an empty list.</summary>
    public static RecentServers Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            var items = JsonSerializer.Deserialize(File.ReadAllText(path), RecentJson.Default.ListServerSpec);
            return new RecentServers(path, items?.Where(s => s.Folder is not null));
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return new RecentServers(path);
        }
    }

    /// <summary>Puts <paramref name="spec"/> first, dropping an older entry for the same place, and saves.</summary>
    public void Add(ServerSpec spec)
    {
        _items = [spec, .. _items.Where(s => !s.SameAs(spec))];
        if (_items.Count > Limit) _items.RemoveRange(Limit, _items.Count - Limit);
        Save();
    }

    private void Save()
    {
        if (_path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_items, RecentJson.Default.ListServerSpec));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

[JsonSerializable(typeof(List<ServerSpec>))]
[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal partial class RecentJson : JsonSerializerContext;
