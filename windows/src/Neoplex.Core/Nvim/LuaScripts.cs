using System.Reflection;

namespace Neoplex.Core.Nvim;

/// <summary>
/// The Lua Neoplex runs in nvim, embedded from Sources/NeoplexCore/Lua, the
/// same files the Mac app sends.
/// </summary>
public static class LuaScripts
{
    public static string Attach => Source("attach");
    public static string Clipboard => Source("clipboard");
    public static string Identity => Source("identity");
    public static string Open => Source("open");
    public static string ScreenLayout => Source("screen_layout");
    public static string ServerList => Source("server_list");
    public static string Relay => Source("relay");
    public static string Bridge => Source("bridge");
    public static string Messages => Source("messages");
    public static string Run => Source("run");

    /// <summary>The names of every embedded script, without ".lua".</summary>
    public static IEnumerable<string> Names =>
        typeof(LuaScripts).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("Lua/", StringComparison.Ordinal))
            .Select(n => n["Lua/".Length..^".lua".Length]);

    /// <summary>The text of Lua/&lt;name&gt;.lua. A missing script is a build bug, so it throws.</summary>
    public static string Source(string name)
    {
        using var stream = typeof(LuaScripts).Assembly.GetManifestResourceStream($"Lua/{name}.lua")
            ?? throw new InvalidOperationException($"Lua/{name}.lua is not embedded in Neoplex.Core");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
