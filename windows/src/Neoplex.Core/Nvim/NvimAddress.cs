namespace Neoplex.Core.Nvim;

/// <summary>
/// Where a running nvim server listens, written so it says which host it
/// lives on. Windows addresses stay bare,
/// as nvim.exe prints them: <c>//./pipe/nvim.4242.0</c>, <c>\\.\pipe\name</c>,
/// <c>host:port</c>. <c>wsl://Ubuntu/run/user/1000/nvim.123.0</c> is a socket
/// in a WSL distro, reached through the relay. <c>ssh://host</c> is
/// recognised but not reachable yet.
/// </summary>
public abstract record NvimAddress(string Text)
{
    public sealed record NamedPipe(string Text, string Server, string PipeName) : NvimAddress(Text);
    public sealed record Tcp(string Text, string Host, int Port) : NvimAddress(Text);
    /// <summary>A Unix socket on Windows itself (AF_UNIX). Sockets in a distro are <see cref="Wsl"/>.</summary>
    public sealed record UnixSocket(string Text, string Path) : NvimAddress(Text);
    public sealed record Wsl(string Text, string Distro, string Path) : NvimAddress(Text);
    public sealed record Ssh(string Text, string Host) : NvimAddress(Text);

    public override string ToString() => Text;

    public static NvimAddress Parse(string text)
    {
        if (text.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
            return new Ssh(text, text["ssh://".Length..].TrimEnd('/'));
        if (text.StartsWith("wsl://", StringComparison.OrdinalIgnoreCase))
        {
            var rest = text["wsl://".Length..];
            int slash = rest.IndexOf('/');
            return slash < 0 ? new Wsl(text, rest, "") : new Wsl(text, rest[..slash], rest[slash..]);
        }
        // \\server\pipe\name, written with either slash.
        var unified = text.Replace('\\', '/');
        if (unified.StartsWith("//", StringComparison.Ordinal))
        {
            var parts = unified[2..].Split('/', 3);
            if (parts.Length == 3 && parts[1].Equals("pipe", StringComparison.OrdinalIgnoreCase) && parts[2].Length > 0)
                return new NamedPipe(text, parts[0].Length == 0 ? "." : parts[0], parts[2].Replace('/', '\\'));
        }
        // host:port, but not a drive letter (C:\...) or a path.
        int colon = text.LastIndexOf(':');
        if (colon > 0 && !text.Contains('/') && !text.Contains('\\')
            && int.TryParse(text.AsSpan(colon + 1), out int port) && port is > 0 and < 65536)
        {
            var host = text[..colon].Trim('[', ']');
            return new Tcp(text, host.Length == 0 ? "127.0.0.1" : host, port);
        }
        return new UnixSocket(text, text);
    }

    /// <summary>A socket in <paramref name="distro"/>, as <c>wsl://distro/path</c>.</summary>
    public static string ForWsl(string distro, string path) => $"wsl://{distro}{path}";

    /// <summary>
    /// An address a server reported (in a <c>restart</c> or <c>connect</c>
    /// event, <c>v:servername</c> or <c>serverlist()</c>), written for any host,
    /// given the host that server runs on. A server listening on every address
    /// (<c>0.0.0.0:port</c>) becomes <c>127.0.0.1:port</c>. A socket a WSL server
    /// reports becomes <c>wsl://distro/path</c>. A bridge endpoint becomes the
    /// server behind it, so Neoplex connects to it directly: a bridge socket in a
    /// distro (<c>…/neoplex/win/nvim.4242.0</c>) is that Windows pipe, and a
    /// bridge pipe (<c>neoplex.wsl.Ubuntu+run+…</c>) is that socket in the distro.
    /// </summary>
    public static string Qualify(string reported, HostId host)
    {
        var parsed = Parse(reported);
        if (parsed is Tcp { Host: "0.0.0.0" or "::" } any) return $"127.0.0.1:{any.Port}";
        if (parsed is NamedPipe { Server: "." } pipe && WslPipeBridge.TargetOf(pipe.PipeName) is { } target) return target;
        if (host.WslDistro is { } distro && parsed is UnixSocket unix && unix.Path.StartsWith('/'))
        {
            if (WslSocketBridge.PipeOf(unix.Path) is { } windows) return windows;
            return ForWsl(distro, unix.Path);
        }
        return reported;
    }

    /// <summary>The address as the server itself knows it: the socket path in the distro for <c>wsl://</c>.</summary>
    public string Native => this is Wsl w ? w.Path : Text;

    /// <summary>A short label for menus: the pipe or socket name, or the address itself.</summary>
    public string Name => this switch
    {
        NamedPipe p => p.PipeName,
        UnixSocket u => LastSegment(u.Path) is { Length: > 0 } n ? n : u.Path,
        Wsl w => LastSegment(w.Path) is { Length: > 0 } n ? n : w.Text,
        _ => Text,
    };

    // Splits on both separators: a Windows path reaches here on Linux too, where Path.GetFileName ignores '\'.
    private static string LastSegment(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        return trimmed[(trimmed.LastIndexOfAny(['/', '\\']) + 1)..];
    }
}

/// <summary>Opens a duplex stream to a running server, through the host it lives on.</summary>
public static class NvimTransport
{
    public sealed class ConnectException(string message, Exception? inner = null) : Exception(message, inner);

    /// <summary>
    /// Connects, retrying "not listening yet" until <paramref name="retryFor"/>
    /// has passed: a server that <c>:restart</c> just started may not have
    /// created its pipe yet.
    /// </summary>
    public static Task<Stream> ConnectAsync(NvimAddress address, TimeSpan retryFor, CancellationToken cancel = default)
    {
        if (address is NvimAddress.Ssh)
            throw new ConnectException($"{address}: nvim.exe can't reach SSH servers (Win32-OpenSSH has no ControlMaster)");
        return Hosts.For(address).ConnectAsync(address, retryFor, cancel);
    }
}
