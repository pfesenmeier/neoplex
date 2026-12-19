using System.Text.Json;
using System.Text.Json.Serialization;

namespace Neoplex.Core.Nvim;

/// <summary>
/// Where to start a server: which host, which folder, and optionally which
/// nvim.
/// </summary>
/// <param name="Host">Windows, or a WSL distro.</param>
/// <param name="Folder">
/// In the host's own path style: <c>C:\src\x</c> on Windows, <c>/home/me/src/x</c>
/// or <c>~/src</c> in WSL. Empty for the host's default: the folder Neoplex
/// was started in on Windows, home in WSL.
/// </param>
/// <param name="Nvim">The nvim binary to run; null lets the host find it.</param>
public sealed record ServerSpec(HostId Host, string Folder, string? Nvim = null)
{
    /// <summary>Compare a recent folder with a live server's cwd in its own home directory.</summary>
    public bool MatchesWorkspace(HostId host, ServerIdentity identity)
    {
        var folder = identity.Home is { Length: > 0 } home
            ? FolderPath.ExpandHome(Folder, home, Host.IsWindows) : Folder;
        return (this with { Folder = folder }).SameAs(new ServerSpec(host, identity.Cwd));
    }

    /// <summary>Same host and folder. Windows paths ignore case and slash direction; Linux paths are compared as they are.</summary>
    public bool SameAs(ServerSpec other) =>
        Host == other.Host
        && (Host.IsWindows
            ? string.Equals(FolderPath.NormalizeWindows(Folder), FolderPath.NormalizeWindows(other.Folder), StringComparison.OrdinalIgnoreCase)
            : FolderPath.NormalizeUnix(Folder) == FolderPath.NormalizeUnix(other.Folder));
}

/// <summary>Path handling for the folder box, for Windows and Linux paths alike.</summary>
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
/// <c>%LOCALAPPDATA%\Neoplex\recent.json</c>; each entry carries its host.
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

    /// <summary>
    /// Reads the file; a missing or broken file is an empty list. Entries from
    /// before hosts (no <c>host</c>) are Windows ones; container entries are
    /// dropped. The old WSL mode's <c>recent-wsl-&lt;distro&gt;.json</c> files
    /// next to it are folded in once and deleted.
    /// </summary>
    public static RecentServers Load(string? path = null)
    {
        path ??= DefaultPath;
        var items = Read(path, defaultHost: HostId.Windows) ?? [];
        bool migrated = false;
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir && Directory.Exists(dir))
        {
            foreach (var old in Directory.GetFiles(dir, "recent-wsl-*.json"))
            {
                var distro = Path.GetFileNameWithoutExtension(old)["recent-wsl-".Length..];
                if (distro.Length > 0 && Read(old, HostId.Wsl(distro)) is { } found)
                    items.AddRange(found.Where(f => !items.Any(i => i.SameAs(f))));
                try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                migrated = true;
            }
        }
        var recent = new RecentServers(path, items);
        if (migrated) recent.Save();
        return recent;
    }

    /// <summary>The entries of one file, or null when it can't be read.</summary>
    private static List<ServerSpec>? Read(string path, HostId defaultHost)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            var items = new List<ServerSpec>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                if (Text(e, "container") is not null) continue;
                if (Text(e, "folder") is not { } folder) continue;
                var host = HostId.Parse(Text(e, "host")) ?? defaultHost;
                items.Add(new ServerSpec(host, folder, Text(e, "nvim")));
            }
            return items;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }

        static string? Text(JsonElement e, string name)
        {
            foreach (var p in e.EnumerateObject())
                if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    return p.Value.GetString();
            return null;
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
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal partial class RecentJson : JsonSerializerContext;
