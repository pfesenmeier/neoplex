using System.IO.Pipes;
using System.Net.Sockets;

namespace Neoplex.Core.Nvim;

/// <summary>
/// Where a running nvim server listens, with the host it lives on
/// (docs/windows.md, Hosts and transports). Native addresses stay bare, as
/// nvim.exe prints them: <c>//./pipe/nvim.4242.0</c>, <c>\\.\pipe\name</c>,
/// <c>host:port</c>, or a Unix socket path. <c>wslc://container/path</c> is
/// a socket inside a WSL container, reached through the relay.
/// <c>ssh://host</c> is recognised but not reachable until the Ssh host.
/// </summary>
public abstract record NvimAddress(string Text)
{
    public sealed record NamedPipe(string Text, string Server, string PipeName) : NvimAddress(Text);
    public sealed record Tcp(string Text, string Host, int Port) : NvimAddress(Text);
    public sealed record UnixSocket(string Text, string Path) : NvimAddress(Text);
    public sealed record Wslc(string Text, string Container, string Path) : NvimAddress(Text);
    public sealed record Ssh(string Text, string Host) : NvimAddress(Text);

    public override string ToString() => Text;

    public static NvimAddress Parse(string text)
    {
        if (text.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
            return new Ssh(text, text["ssh://".Length..].TrimEnd('/'));
        if (text.StartsWith("wslc://", StringComparison.OrdinalIgnoreCase))
        {
            var rest = text["wslc://".Length..];
            int slash = rest.IndexOf('/');
            return slash < 0 ? new Wslc(text, rest, "") : new Wslc(text, rest[..slash], rest[slash..]);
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

    /// <summary>
    /// An address a server reported (in a <c>restart</c> or <c>connect</c>
    /// event, or <c>serverlist()</c>), made reachable from Windows given the
    /// address that server was reached at (<paramref name="via"/>,
    /// <c>wslc://container/</c> for a server in a container). A server
    /// listening on every address (<c>0.0.0.0:port</c>, as Neoplex starts
    /// one in a container) becomes <c>127.0.0.1:port</c>. A Unix socket of a
    /// server in a container becomes <c>wslc://container/path</c>, so it goes
    /// through the relay. Other TCP addresses stay as they are.
    /// </summary>
    public static string Qualify(string reported, string? via)
    {
        if (Parse(reported) is Tcp { Host: "0.0.0.0" or "::" } any) return $"127.0.0.1:{any.Port}";
        if (via is null || Parse(via) is not Wslc wslc) return reported;
        return Parse(reported) is UnixSocket unix && unix.Path.StartsWith('/')
            ? $"wslc://{wslc.Container}{unix.Path}"
            : reported;
    }

    /// <summary>The address as the server itself knows it: the socket path inside the container for <c>wslc://</c>.</summary>
    public string Native => this is Wslc w ? w.Path : Text;

    /// <summary>A short label for menus: the pipe or socket name, or the address itself.</summary>
    public string Name => this switch
    {
        NamedPipe p => p.PipeName,
        UnixSocket u => System.IO.Path.GetFileName(u.Path.TrimEnd('/')) is { Length: > 0 } n ? n : u.Path,
        Wslc w => $"{w.Container}: {System.IO.Path.GetFileName(w.Path.TrimEnd('/'))}",
        _ => Text,
    };
}

/// <summary>Opens a duplex stream to a running server.</summary>
public static class NvimTransport
{
    public sealed class ConnectException(string message, Exception? inner = null) : Exception(message, inner);

    /// <summary>
    /// Connects, retrying "not listening yet" until <paramref name="retryFor"/>
    /// has passed: a server that <c>:restart</c> just started may not have
    /// created its pipe yet.
    /// </summary>
    public static async Task<Stream> ConnectAsync(NvimAddress address, TimeSpan retryFor, CancellationToken cancel = default)
    {
        var deadline = DateTime.UtcNow + retryFor;
        while (true)
        {
            try
            {
                return await ConnectOnceAsync(address, deadline, cancel);
            }
            catch (Exception e) when (IsRetryable(e) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, cancel);
            }
            catch (Exception e) when (e is IOException or SocketException or TimeoutException or UnauthorizedAccessException)
            {
                throw new ConnectException($"could not connect to {address}: {e.Message}", e);
            }
        }
    }

    private static async Task<Stream> ConnectOnceAsync(NvimAddress address, DateTime deadline, CancellationToken cancel)
    {
        switch (address)
        {
            case NvimAddress.NamedPipe pipe:
            {
                // Asynchronous, so the reader thread's Read and another thread's Write
                // don't wait for each other: on a synchronous handle Windows runs one at a time.
                var stream = new NamedPipeClientStream(pipe.Server, pipe.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                // ConnectAsync waits for the pipe to exist, up to the timeout.
                int ms = (int)Math.Clamp((deadline - DateTime.UtcNow).TotalMilliseconds, 100, int.MaxValue);
                try
                {
                    await stream.ConnectAsync(ms, cancel);
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
                return stream;
            }
            case NvimAddress.Tcp tcp:
            {
                var client = new TcpClient { NoDelay = true };
                try
                {
                    await client.ConnectAsync(tcp.Host, tcp.Port, cancel);
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
                return client.GetStream();
            }
            case NvimAddress.UnixSocket unix:
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(unix.Path), cancel);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
                return new NetworkStream(socket, ownsSocket: true);
            }
            case NvimAddress.Wslc wslc:
                // The relay retries inside the container, so one wslc.exe covers the whole wait.
                return await WslcRelay.ConnectAsync(wslc,deadline - DateTime.UtcNow is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero, cancel);
            case NvimAddress.Ssh:
                throw new ConnectException($"{address}: nvim.exe can't reach SSH servers (Win32-OpenSSH has no ControlMaster)");
            default:
                throw new ConnectException($"{address}: unknown address");
        }
    }

    private static bool IsRetryable(Exception e) => e switch
    {
        TimeoutException => true,
        FileNotFoundException => true,
        SocketException s => s.SocketErrorCode is SocketError.ConnectionRefused or SocketError.AddressNotAvailable
            or SocketError.TryAgain or SocketError.ConnectionReset,
        // ERROR_PIPE_BUSY: every instance is taken for a moment.
        IOException io => (io.HResult & 0xFFFF) == 231,
        _ => false,
    };
}
