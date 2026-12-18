using System.Diagnostics;

namespace Neoplex.Core.Nvim;

/// <summary>
/// Where nvim runs and how to reach servers there (docs/design/hosts.md).
/// Everything that depends on the host lives behind this interface; nothing
/// else asks "is this WSL?".
/// </summary>
public interface INvimHost
{
    HostId Id { get; }

    /// <summary>"Windows", or the distro's name.</summary>
    string Label { get; }

    /// <summary>The host can run things: always for Windows; wsl.exe present for a distro.</summary>
    bool Available { get; }

    /// <summary>True when paths are Windows paths (backslashes, drive letters, no case).</summary>
    bool WindowsPaths { get; }

    // Starting

    /// <summary>
    /// The process that runs <c>nvim</c> with <paramref name="arguments"/> (which
    /// already hold --embed and any files, in this host's path style) in
    /// <paramref name="folder"/>, or the host's default folder when null or empty.
    /// <paramref name="nvim"/> overrides the binary; null lets the host find it.
    /// <paramref name="pathPrefix"/> goes in front of PATH where that makes sense.
    /// Throws <see cref="HostException"/> when nvim can't be found or the host can't run.
    /// </summary>
    Task<ProcessStartInfo> EmbedStartInfoAsync(string? nvim, IReadOnlyList<string> arguments, string? folder, IReadOnlyList<string> pathPrefix);

    /// <summary>The nvim this host would run, or null when there is none.</summary>
    Task<string?> FindNvimAsync();

    // Reaching

    /// <summary>True when <paramref name="address"/> is a server on this host.</summary>
    bool Owns(NvimAddress address);

    /// <summary>
    /// A duplex stream to the server, retrying "not listening yet" for
    /// <paramref name="retry"/>. Throws <see cref="NvimTransport.ConnectException"/>.
    /// </summary>
    Task<Stream> ConnectAsync(NvimAddress address, TimeSpan retry, CancellationToken cancel = default);

    /// <summary>The servers running on this host, with their addresses written so any host can parse them.</summary>
    Task<List<KnownServer>> DiscoverAsync(CancellationToken cancel = default);

    // Paths

    /// <summary>A Windows path as this host sees it, or null when the host can't see it. Paths already in the host's style pass.</summary>
    string? FromWindowsPath(string path);

    /// <summary>A path of this host as Windows sees it, or null when Windows can't.</summary>
    string? ToWindowsPath(string path);

    /// <summary>The user's home folder on this host, or null when the host doesn't answer.</summary>
    Task<string?> HomeAsync();

    /// <summary>The folders directly inside <paramref name="folder"/>, as full paths sorted by name; null when it isn't a folder.</summary>
    Task<List<string>?> DirectoriesAsync(string folder, CancellationToken cancel = default);
}

/// <summary>A host could not do what was asked: WSL is missing, nvim isn't installed, wsl.exe timed out.</summary>
public sealed class HostException(string message, Exception? inner = null) : Exception(message, inner);
