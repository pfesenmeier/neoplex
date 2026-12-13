namespace Neoplex.App;

/// <summary>
/// Command line: <c>Neoplex [--nvim path] [--container name] [--folder dir] [--server address] [--record file.nvrec] [--allow-old-nvim] [files...]</c>.
/// The same flags as the Mac app where they exist there. --server attaches to a running
/// server instead of starting one; closing that window detaches and leaves it running.
/// --container starts nvim in a WSL container (wslc exec) instead of nvim.exe; with --server it
/// says which container that server runs in. --folder is the folder a new server starts in, written
/// the destination's way (a Windows path, or a container path with --container).
/// </summary>
public sealed record AppArguments(string? Nvim, string? Server, string? RecordPath, bool AllowOldNvim, IReadOnlyList<string> Files)
{
    /// <summary>The WSL container to start nvim in, from --container.</summary>
    public string? Container { get; init; }

    /// <summary>The folder to start nvim in, from --folder or the + popover. Unused with Server.</summary>
    public string? Folder { get; init; }

    /// <summary>The window started the server named by Server, so closing its tab may quit it.</summary>
    public bool OwnsServer { get; init; }

    /// <summary>If Server can't be reached, close the tab without a message (reopening a server left by :connect).</summary>
    public bool QuietIfGone { get; init; }

    public static AppArguments Parse(string[] args)
    {
        string? nvim = null, server = null, record = null, container = null, folder = null;
        bool allowOld = false;
        var files = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--nvim" when i + 1 < args.Length: nvim = args[++i]; break;
                case "--server" when i + 1 < args.Length: server = args[++i]; break;
                case "--container" when i + 1 < args.Length: container = args[++i]; break;
                case "--folder" when i + 1 < args.Length: folder = args[++i]; break;
                case "--record" when i + 1 < args.Length: record = args[++i]; break;
                case "--allow-old-nvim": allowOld = true; break;
                case "--": files.AddRange(args[(i + 1)..]); i = args.Length; break;
                default: files.Add(args[i]); break;
            }
        }
        return new AppArguments(nvim, server, record, allowOld, files) { Container = container, Folder = folder };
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
