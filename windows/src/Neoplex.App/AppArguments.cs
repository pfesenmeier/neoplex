namespace Neoplex.App;

/// <summary>
/// Command line: <c>Neoplex [--nvim path] [--record file.nvrec] [--allow-old-nvim] [files...]</c>.
/// The same flags as the Mac app where they exist there.
/// </summary>
public sealed record AppArguments(string? Nvim, string? RecordPath, bool AllowOldNvim, IReadOnlyList<string> Files)
{
    public static AppArguments Parse(string[] args)
    {
        string? nvim = null, record = null;
        bool allowOld = false;
        var files = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--nvim" when i + 1 < args.Length: nvim = args[++i]; break;
                case "--record" when i + 1 < args.Length: record = args[++i]; break;
                case "--allow-old-nvim": allowOld = true; break;
                case "--": files.AddRange(args[(i + 1)..]); i = args.Length; break;
                default: files.Add(args[i]); break;
            }
        }
        return new AppArguments(nvim, record, allowOld, files);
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
