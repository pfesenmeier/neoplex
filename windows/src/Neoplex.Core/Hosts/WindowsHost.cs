using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;

namespace Neoplex.Core.Nvim;

/// <summary>nvim.exe on this machine: started directly, reached over named pipes and TCP.</summary>
public sealed class WindowsHost : INvimHost
{
    internal WindowsHost() { }

    public HostId Id => HostId.Windows;
    public string Label => "Windows";
    public bool Available => true;
    public bool WindowsPaths => true;

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public Task<ProcessStartInfo> EmbedStartInfoAsync(string? nvim, IReadOnlyList<string> arguments, string? folder, IReadOnlyList<string> pathPrefix)
    {
        var executable = NvimLocator.Find(nvim)
            ?? throw new HostException(nvim is null
                ? "Neoplex could not find nvim.exe.\n\nInstall Neovim (winget install Neovim.Neovim), put it on PATH, "
                    + "or set the Neovim path in Settings, start Neoplex with --nvim <path>, or set NEOPLEX_NVIM."
                : $"There is no nvim at {nvim}.");
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = string.IsNullOrEmpty(folder)
                ? Environment.CurrentDirectory
                : Environment.ExpandEnvironmentVariables(FolderPath.ExpandHome(folder, Home, windows: true)),
        };
        foreach (var a in arguments) start.ArgumentList.Add(a);
        if (pathPrefix.Count > 0)
            start.Environment["PATH"] = string.Join(Path.PathSeparator, [.. pathPrefix, Environment.GetEnvironmentVariable("PATH") ?? ""]);
        return Task.FromResult(start);
    }

    public Task<string?> FindNvimAsync() => Task.FromResult(NvimLocator.Find());

    public bool Owns(NvimAddress address) => address is NvimAddress.NamedPipe or NvimAddress.Tcp or NvimAddress.UnixSocket;

    public async Task<Stream> ConnectAsync(NvimAddress address, TimeSpan retry, CancellationToken cancel = default)
    {
        var deadline = DateTime.UtcNow + retry;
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
                throw new NvimTransport.ConnectException($"could not connect to {address}: {e.Message}", e);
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
            default:
                throw new NvimTransport.ConnectException($"{address}: not an address on Windows");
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

    /// <summary>nvim.exe's pipes, probed. Bridge pipes (<c>neoplex.*</c>) are left out: they are WSL servers.</summary>
    public Task<List<KnownServer>> DiscoverAsync(CancellationToken cancel = default) => ServerDiscovery.ScanAsync();

    public string? FromWindowsPath(string path) => path;
    public string? ToWindowsPath(string path) => path;
    public Task<string?> HomeAsync() => Task.FromResult<string?>(Home);

    public Task<List<string>?> DirectoriesAsync(string folder, CancellationToken cancel = default)
    {
        try
        {
            return Task.FromResult<List<string>?>([.. new DirectoryInfo(folder).EnumerateDirectories()
                .Where(d => !d.Attributes.HasFlag(FileAttributes.Hidden) && !d.Attributes.HasFlag(FileAttributes.System))
                .Select(d => d.FullName)
                .Order(StringComparer.OrdinalIgnoreCase)]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return Task.FromResult<List<string>?>(null);
        }
    }
}
