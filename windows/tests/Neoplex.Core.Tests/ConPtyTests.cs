using System.Diagnostics;
using Neoplex.Core.Nvim;

namespace Neoplex.Core.Tests;

/// <summary>
/// The bundled ConPTY on nvim's PATH is the one :terminal uses (the W2 exit
/// test). Release nvim builds don't log which ConPTY they loaded, so this
/// looks for the OpenConsole.exe that only the newer ConPTY starts.
/// </summary>
public class ConPtyTests
{
    private static readonly string ConPtyDir = Path.Combine(AppContext.BaseDirectory, "conpty");

    [Fact]
    public void BundledFilesAreLaidOutAsConptyDllExpects()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "ConPTY is Windows only");
        Assert.True(File.Exists(Path.Combine(ConPtyDir, "conpty.dll")));
        Assert.True(File.Exists(Path.Combine(ConPtyDir, "x64", "OpenConsole.exe")));
        Assert.True(File.Exists(Path.Combine(ConPtyDir, "arm64", "OpenConsole.exe")));
    }

    [Fact]
    public async Task PtyJobsUseTheBundledConPty()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "ConPTY is Windows only");
        var nvim = NvimLocator.Find();
        Assert.SkipWhen(nvim is null, "no nvim on PATH");
        Assert.True(await OpenConsoleRunsForAPtyJob(nvim, [ConPtyDir]), "no OpenConsole.exe from the bundled ConPTY ran");
    }

    [Fact]
    public async Task WithoutThePrefixNvimUsesTheSystemConPty()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "ConPTY is Windows only");
        var nvim = NvimLocator.Find();
        Assert.SkipWhen(nvim is null, "no nvim on PATH");
        Assert.False(await OpenConsoleRunsForAPtyJob(nvim, []), "the bundled OpenConsole.exe ran without being on PATH");
    }

    private static async Task<bool> OpenConsoleRunsForAPtyJob(string nvim, IReadOnlyList<string> prefix)
    {
        using var client = new NvimClient(new NvimClient.Options
        {
            Spec = new(HostId.Windows, "", nvim),
            ExtraArguments = ["--clean", "-n"],
            AllowOlderNvim = true,
            PathPrefix = prefix,
        });
        await client.StartAsync();
        client.Command("lua vim.fn.jobstart({'ping', '-n', '4', '127.0.0.1'}, {pty = true})");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            foreach (var p in Process.GetProcessesByName("OpenConsole"))
            {
                using (p)
                {
                    string? path = null;
                    try { path = p.MainModule?.FileName; } catch (System.ComponentModel.Win32Exception) { }
                    if (path is not null && path.StartsWith(ConPtyDir, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            await Task.Delay(50);
        }
        return false;
    }
}
