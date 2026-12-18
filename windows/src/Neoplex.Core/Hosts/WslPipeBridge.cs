using System.IO.Pipes;

namespace Neoplex.Core.Nvim;

/// <summary>
/// Windows → WSL (docs/design/hosts.md, Bridges): a named pipe on Windows
/// that leads to one nvim server in a distro, so nvim.exe can <c>:connect</c>
/// to it. Served in-process: each connection runs the Lua relay into the
/// distro, as Neoplex's own connections do. The pipe lives as long as this
/// object, which belongs to <see cref="HostBridges"/>.
/// </summary>
public sealed class WslPipeBridge : IDisposable
{
    /// <summary>Every bridge pipe's name starts with this, which keeps them out of the Windows pipe scan.</summary>
    public const string Prefix = "neoplex.wsl.";

    /// <summary>The <c>wsl://</c> address of the server behind the pipe.</summary>
    public string Target { get; }
    public string PipeName { get; }
    /// <summary>The pipe as nvim.exe writes it.</summary>
    public string Address => "//./pipe/" + PipeName;

    private readonly CancellationTokenSource _stop = new();

    private WslPipeBridge(string target, string pipeName)
    {
        Target = target;
        PipeName = pipeName;
        _ = AcceptLoopAsync();
    }

    /// <summary>Starts serving the pipe for <paramref name="target"/>. Null when its path can't be written as a pipe name.</summary>
    public static WslPipeBridge? Start(string target) =>
        PipeNameFor(target) is { } name ? new WslPipeBridge(target, name) : null;

    /// <summary>
    /// The pipe name for a <c>wsl://distro/path</c> address:
    /// <c>neoplex.wsl.Ubuntu+run+user+1000+nvim.123.0</c>. Distro names never
    /// hold a <c>+</c>, so the first one ends it. Null for a path with a
    /// <c>+</c> or a backslash, which couldn't be read back.
    /// </summary>
    public static string? PipeNameFor(string target)
    {
        if (NvimAddress.Parse(target) is not NvimAddress.Wsl { Distro.Length: > 0, Path.Length: > 1 } wsl) return null;
        if (!wsl.Path.StartsWith('/') || wsl.Path.IndexOfAny(['+', '\\']) >= 0 || wsl.Distro.Contains('+')) return null;
        return Prefix + wsl.Distro + wsl.Path.Replace('/', '+');
    }

    /// <summary>The <c>wsl://</c> address a bridge pipe leads to, or null when the name isn't a bridge's.</summary>
    public static string? TargetOf(string pipeName)
    {
        if (!pipeName.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = pipeName[Prefix.Length..];
        int plus = rest.IndexOf('+');
        if (plus <= 0 || plus == rest.Length - 1) return null;
        return NvimAddress.ForWsl(rest[..plus], rest[plus..].Replace('+', '/'));
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                // Only this user's processes may open it, as with nvim.exe's own pipes.
                pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (IOException)
            {
                // Another Neoplex serves this name; try again later rather than spin.
                try { await Task.Delay(TimeSpan.FromSeconds(5), _stop.Token); } catch (OperationCanceledException) { return; }
                continue;
            }
            try
            {
                await pipe.WaitForConnectionAsync(_stop.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
            {
                await pipe.DisposeAsync();
                if (_stop.IsCancellationRequested) return;
                continue;
            }
            _ = ServeAsync(pipe);
        }
    }

    /// <summary>One client: relay into the distro and copy both ways until either side ends.</summary>
    private async Task ServeAsync(NamedPipeServerStream client)
    {
        Stream? server = null;
        try
        {
            server = await NvimTransport.ConnectAsync(NvimAddress.Parse(Target), TimeSpan.FromSeconds(2), _stop.Token);
            using var done = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            var up = client.CopyToAsync(server, done.Token);
            var down = server.CopyToAsync(client, done.Token);
            await Task.WhenAny(up, down);
            done.Cancel();
        }
        catch (Exception e) when (e is NvimTransport.ConnectException or IOException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            if (server is not null) await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    public void Dispose() => _stop.Cancel();
}
