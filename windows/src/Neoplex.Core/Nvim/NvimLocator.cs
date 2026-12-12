namespace Neoplex.Core.Nvim;

/// <summary>
/// Finds nvim.exe: --nvim and NEOPLEX_NVIM first, then PATH, then the usual
/// winget, Scoop and Chocolatey locations (docs/windows.md, W2).
/// </summary>
public static class NvimLocator
{
    public static string? Find(string? explicitPath = null)
    {
        foreach (var candidate in Candidates(explicitPath))
        {
            if (string.IsNullOrEmpty(candidate) || !File.Exists(candidate)) continue;
            return PreferRealExecutable(Path.GetFullPath(candidate));
        }
        return null;
    }

    private static IEnumerable<string?> Candidates(string? explicitPath)
    {
        yield return explicitPath;
        yield return Environment.GetEnvironmentVariable("NEOPLEX_NVIM");

        var exe = OperatingSystem.IsWindows() ? "nvim.exe" : "nvim";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (dir.Length == 0) continue;
            string path;
            try { path = Path.Combine(dir.Trim('"'), exe); } catch (ArgumentException) { continue; }
            yield return path;
        }

        if (!OperatingSystem.IsWindows()) yield break;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Path.Combine(programFiles, "Neovim", "bin", "nvim.exe");                 // winget / MSI
        yield return Path.Combine(Environment.GetEnvironmentVariable("SCOOP") ?? Path.Combine(home, "scoop"),
            "apps", "neovim", "current", "bin", "nvim.exe");                                  // Scoop
        yield return Path.Combine(Environment.GetEnvironmentVariable("ChocolateyToolsLocation") ?? @"C:\tools",
            "neovim", "nvim-win64", "bin", "nvim.exe");                                       // Chocolatey
    }

    /// <summary>
    /// Scoop puts a shim exe on PATH that starts the real nvim as a child.
    /// Spawn the real one, so the process we watch is nvim itself.
    /// </summary>
    private static string PreferRealExecutable(string path)
    {
        var dir = Path.GetDirectoryName(path) ?? "";
        if (Path.GetFileName(dir).Equals("shims", StringComparison.OrdinalIgnoreCase))
        {
            var scoopRoot = Path.GetDirectoryName(dir) ?? "";
            var real = Path.Combine(scoopRoot, "apps", "neovim", "current", "bin", "nvim.exe");
            if (File.Exists(real)) return real;
        }
        return path;
    }
}
