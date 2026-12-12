using System.Diagnostics;
using Neoplex.Core.Nvim;

namespace Neoplex.Core.Tests;

public class LuaScriptsTests
{
    [Fact]
    public void EmbedsEveryFileTheMacAppHas()
    {
        var files = Directory.GetFiles(Path.Combine(TestPaths.RepoRoot, "Sources", "NeoplexCore", "Lua"), "*.lua")
            .Select(Path.GetFileNameWithoutExtension).Order();
        Assert.Equal(files, LuaScripts.Names.Order());
        Assert.Contains("vim.g.clipboard", LuaScripts.Clipboard);
    }

    /// <summary>Every script compiles in the nvim on PATH. Skipped when there is none.</summary>
    [Fact]
    public void ScriptsCompileInNvim()
    {
        var nvim = NvimLocator.Find();
        Assert.SkipWhen(nvim is null, "no nvim on PATH");
        var dir = Directory.CreateTempSubdirectory("neoplex-lua-");
        try
        {
            var check = Path.Combine(dir.FullName, "check.lua");
            File.WriteAllText(check, "for _, f in ipairs(arg) do assert(loadfile(f)) end");
            var start = new ProcessStartInfo(nvim) { RedirectStandardError = true };
            foreach (var a in new[] { "--clean", "--headless", "-l", check }) start.ArgumentList.Add(a);
            foreach (var name in LuaScripts.Names)
            {
                var path = Path.Combine(dir.FullName, name + ".lua");
                File.WriteAllText(path, LuaScripts.Source(name));
                start.ArgumentList.Add(path);
            }
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(10)), "nvim did not exit");
            Assert.True(process.ExitCode == 0, errors);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
