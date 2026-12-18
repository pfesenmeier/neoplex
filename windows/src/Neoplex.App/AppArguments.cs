using Neoplex.Core;
using Neoplex.Core.Nvim;

namespace Neoplex.App;

/// <summary>
/// Command line: <c>Neoplex [--nvim path] [--host windows|wsl:distro] [--folder dir] [--server address] [--record file.nvrec] [--allow-old-nvim] [files...]</c>.
/// The same flags as the Mac app where they exist there. --server attaches to a running
/// server instead of starting one; closing that window detaches and leaves it running.
/// Without --server a new server starts where the settings say (docs/design/hosts.md,
/// Settings); --host, --folder and --nvim override that. --folder is a Windows path, or
/// one in the host's own style; files are Windows paths, translated for the host.
/// </summary>
public sealed record AppArguments(string? Nvim, string? Server, string? RecordPath, bool AllowOldNvim, IReadOnlyList<string> Files)
{
    /// <summary>The host a new server starts on, from --host or the + dialog. Null for the settings' default.</summary>
    public HostId? Host { get; init; }

    /// <summary>The folder to start nvim in, from --folder or the + dialog. Unused with Server.</summary>
    public string? Folder { get; init; }

    /// <summary>The window started the server named by Server, so closing its tab may quit it.</summary>
    public bool OwnsServer { get; init; }

    /// <summary>If Server can't be reached, close the tab without a message (reopening a server left by :connect).</summary>
    public bool QuietIfGone { get; init; }

    /// <summary>These arguments with nothing about where a new server runs, so the settings decide.</summary>
    public AppArguments ForDefaultServer() => this with { Server = null, Host = null, Folder = null, Files = [], OwnsServer = false, QuietIfGone = false };

    /// <summary>
    /// What a new server runs: the host, folder and nvim given here, else the
    /// settings' default. The settings' folder and nvim only apply on their
    /// own host. A folder given here is translated for the host.
    /// </summary>
    public ServerSpec NewServerSpec(AppSettings settings)
    {
        var fallback = settings.DefaultServer;
        var host = Host ?? fallback.Host;
        bool sameHost = host == fallback.Host;
        var folder = Folder is { } given ? Hosts.Get(host).FromWindowsPath(given) ?? "" : sameHost ? fallback.Folder : "";
        // --nvim is an nvim.exe path, so it only applies on Windows.
        var nvim = (host.IsWindows ? Nvim : null) ?? (sameHost ? fallback.Nvim : null);
        return new ServerSpec(host, folder, string.IsNullOrWhiteSpace(nvim) ? null : nvim);
    }

    public static AppArguments Parse(string[] args)
    {
        string? nvim = null, server = null, record = null, folder = null;
        HostId? host = null;
        bool allowOld = false;
        var files = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--nvim" when i + 1 < args.Length: nvim = args[++i]; break;
                case "--server" when i + 1 < args.Length: server = args[++i]; break;
                case "--host" when i + 1 < args.Length: host = HostId.Parse(args[++i]); break;
                case "--folder" when i + 1 < args.Length: folder = args[++i]; break;
                case "--record" when i + 1 < args.Length: record = args[++i]; break;
                case "--allow-old-nvim": allowOld = true; break;
                case "--": files.AddRange(args[(i + 1)..]); i = args.Length; break;
                default: files.Add(args[i]); break;
            }
        }
        return new AppArguments(nvim, server, record, allowOld, files) { Host = host, Folder = folder };
    }
}

/// <summary>Writes to the debugger and to %LOCALAPPDATA%\Neoplex\neoplex.log.</summary>
public static class Log
{
    private static readonly string Path_ = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Neoplex", "neoplex.log");
    private static readonly object Lock = new();

    public static void Write(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {message}";
        System.Diagnostics.Debug.WriteLine(line);
        lock (Lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path_)!);
                File.AppendAllText(Path_, line + Environment.NewLine);
            }
            catch (IOException) { }
        }
    }
}
