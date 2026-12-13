using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Neoplex.Core.Nvim;

/// <summary>
/// Runs things in a WSL container through <c>wslc.exe</c> (docs/wslc.md).
/// The user owns the container: Neoplex never creates, builds or removes
/// one, it only starts a stopped one and runs nvim in it with <c>exec</c>.
/// Servers Neoplex starts listen on a port the container publishes, so
/// their addresses are plain <c>127.0.0.1:port</c>.
/// </summary>
public static class Wslc
{
    public sealed class WslcException(string message, Exception? inner = null) : Exception(message, inner);

    /// <summary>The container Neoplex suggests in its setup steps (docs/wslc.md, The shape).</summary>
    public const string DefaultContainer = "neoplex-dev";

    /// <summary>
    /// wslc.exe from the WSL install folder, else from PATH. Null when WSL
    /// containers are not installed. A shell started before <c>wsl --update</c>
    /// doesn't have the folder on PATH yet, so the folder is checked first.
    /// </summary>
    public static string? Executable { get; } = FindExecutable();

    private static string? FindExecutable()
    {
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WSL", "wslc.exe");
        if (File.Exists(installed)) return installed;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim('"'), "wslc.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// How long to wait for wslc.exe to answer: the first call after a reboot
    /// boots the container session (about 3.5 s), and a stopped container
    /// then needs <c>wslc container start</c>.
    /// </summary>
    public static TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(20);

    private static readonly ConcurrentDictionary<string, Task> Ready = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Makes sure <paramref name="container"/> is running and has its
    /// <c>$XDG_RUNTIME_DIR</c>, so nvim's default socket and
    /// <c>serverlist()</c> work. Asked once per container; a failure, or
    /// <see cref="Forget"/>, makes the next call ask again.
    /// </summary>
    public static Task EnsureRunningAsync(string container)
    {
        var task = Ready.GetOrAdd(container, c => EnsureRunningUncachedAsync(c));
        task.ContinueWith(t => Ready.TryRemove(new(container, task)), TaskContinuationOptions.NotOnRanToCompletion);
        return task;
    }

    /// <summary>Forgets that a container was running, after a connection to it failed.</summary>
    public static void Forget(string container) => Ready.TryRemove(container, out _);

    /// <summary>Creates the runtime directory nvim puts its sockets in; nothing in a container does.</summary>
    private const string Prepare = "mkdir -p -m 700 \"${XDG_RUNTIME_DIR:-/tmp/run-$(id -un)}\"";

    private static async Task EnsureRunningUncachedAsync(string container)
    {
        var (code, _, error) = await RunAsync(ExecStartInfo(container, ["sh", "-c", Prepare]), StartTimeout, default);
        if (code == 0) return;

        // Most likely stopped: after a reboot only --restart always containers come back by themselves.
        var start = NewStartInfo();
        foreach (var a in new[] { "container", "start", container }) start.ArgumentList.Add(a);
        var (startCode, _, startError) = await RunAsync(start, StartTimeout, default);
        if (startCode != 0)
            throw new WslcException($"could not start container {container}: {FirstLine(startError.Length > 0 ? startError : error)}");

        (code, _, error) = await RunAsync(ExecStartInfo(container, ["sh", "-c", Prepare]), StartTimeout, default);
        if (code != 0) throw new WslcException($"could not run a command in container {container}: {FirstLine(error)}");
    }

    /// <summary>
    /// The container ports published on Windows' loopback under the same
    /// number, from <c>wslc container inspect</c>. Only those work as nvim
    /// addresses: a server on <c>0.0.0.0:7700</c> in the container, and
    /// after <c>:restart</c>, is then <c>127.0.0.1:7700</c> on Windows too.
    /// </summary>
    public static async Task<List<int>> PublishedPortsAsync(string container)
    {
        var start = NewStartInfo();
        foreach (var a in new[] { "container", "inspect", "--format", "json", container }) start.ArgumentList.Add(a);
        var (code, output, _) = await RunAsync(start, StartTimeout, default);
        return code == 0 ? ParsePublishedPorts(output) : [];
    }

    /// <summary>Reads the <c>Ports</c> map of <c>wslc container inspect</c>: TCP ports whose host port is the same number, on loopback or all addresses.</summary>
    public static List<int> ParsePublishedPorts(string json)
    {
        var ports = new List<int>();
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0
                ? doc.RootElement[0] : doc.RootElement;
            if (!root.TryGetProperty("Ports", out var map) || map.ValueKind != System.Text.Json.JsonValueKind.Object) return ports;
            foreach (var entry in map.EnumerateObject())
            {
                var parts = entry.Name.Split('/');
                if (parts.Length != 2 || parts[1] != "tcp" || !int.TryParse(parts[0], out int port)) continue;
                if (entry.Value.ValueKind != System.Text.Json.JsonValueKind.Array) continue;
                foreach (var binding in entry.Value.EnumerateArray())
                {
                    var hostIp = binding.TryGetProperty("HostIp", out var ip) ? ip.GetString() ?? "" : "";
                    var hostPort = binding.TryGetProperty("HostPort", out var hp) ? hp.GetString() : null;
                    if (hostPort == parts[0] && hostIp is "" or "127.0.0.1" or "0.0.0.0")
                    {
                        ports.Add(port);
                        break;
                    }
                }
            }
        }
        catch (System.Text.Json.JsonException) { }
        ports.Sort();
        return ports;
    }

    /// <summary>
    /// A published port no nvim answers on yet, or null when the container
    /// publishes none. Two windows starting at the same moment can pick the
    /// same port; the second nvim then fails to listen and says so.
    /// </summary>
    public static async Task<int?> FreePortAsync(string container)
    {
        foreach (var port in await PublishedPortsAsync(container))
        {
            // The forwarder accepts even with nothing behind it, so ask nvim itself.
            if (!await NvimClient.AnswersAsync(new NvimAddress.Tcp($"127.0.0.1:{port}", "127.0.0.1", port)))
                return port;
        }
        return null;
    }

    /// <summary>A container from <c>wslc container list</c>.</summary>
    public sealed record ContainerInfo(string Name, bool Running);

    /// <summary>Every container, running or stopped, running ones first, each group by name.</summary>
    public static async Task<List<ContainerInfo>> ListContainersAsync()
    {
        var start = NewStartInfo();
        foreach (var a in new[] { "container", "list", "--all", "--format", "json" }) start.ArgumentList.Add(a);
        var (code, output, _) = await RunAsync(start, StartTimeout, default);
        return code == 0 ? ParseContainerList(output) : [];
    }

    /// <summary>Reads <c>wslc container list --format json</c>: one JSON object per line, or one array.</summary>
    public static List<ContainerInfo> ParseContainerList(string json)
    {
        var containers = new List<ContainerInfo>();
        void Add(System.Text.Json.JsonElement e)
        {
            if (e.ValueKind != System.Text.Json.JsonValueKind.Object) return;
            if (!e.TryGetProperty("Names", out var names) || names.GetString() is not { Length: > 0 } name) return;
            var state = e.TryGetProperty("State", out var s) ? s.GetString() : null;
            // Names can hold several, comma-separated; the first is the one to use.
            containers.Add(new ContainerInfo(name.Split(',')[0].Trim().TrimStart('/'), string.Equals(state, "running", StringComparison.OrdinalIgnoreCase)));
        }
        var trimmed = json.Trim();
        var lines = trimmed.StartsWith('[') ? [trimmed] : trimmed.Split('\n');
        foreach (var line in lines)
        {
            if (line.Trim().Length == 0) continue;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var e in doc.RootElement.EnumerateArray()) Add(e);
                else Add(doc.RootElement);
            }
            catch (System.Text.Json.JsonException) { }
        }
        return [.. containers.OrderBy(c => !c.Running).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private static readonly ConcurrentDictionary<string, string> Homes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The container user's home folder, asked once per container. Null if the container doesn't answer.</summary>
    public static async Task<string?> HomeAsync(string container)
    {
        if (Homes.TryGetValue(container, out var home)) return home;
        var (code, output, _) = await RunAsync(ExecStartInfo(container, ["sh", "-c", "printf %s \"$HOME\""]), TimeSpan.FromSeconds(5), default);
        if (code != 0 || output.Trim() is not { Length: > 0 } found) return null;
        return Homes[container] = found.Trim();
    }

    /// <summary>
    /// The folders directly inside <paramref name="directory"/> in a running
    /// container, as full paths sorted by name; null when it isn't a folder or
    /// the container doesn't answer. Used to complete the folder box.
    /// </summary>
    public static async Task<List<string>?> DirectoriesAsync(string container, string directory, CancellationToken cancel = default)
    {
        const string script = "[ -d \"$1\" ] || exit 3; find \"$1\" -mindepth 1 -maxdepth 1 -type d 2>/dev/null | sort | head -n 500";
        try
        {
            var (code, output, _) = await RunAsync(ExecStartInfo(container, ["sh", "-c", script, "sh", directory]), TimeSpan.FromSeconds(5), cancel);
            if (code != 0) return null;
            return [.. output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0)];
        }
        catch (WslcException)
        {
            return null;
        }
    }

    /// <summary>
    /// A wslc.exe start info that runs nvim with <paramref name="arguments"/>
    /// in <paramref name="container"/>, in <paramref name="directory"/> (a
    /// container path, or null for the image's working directory). The
    /// environment is the image's: no login shell is asked.
    /// </summary>
    public static ProcessStartInfo NvimStartInfo(string container, IEnumerable<string> arguments, string? directory = null) =>
        ExecStartInfo(container, ["nvim", .. arguments], directory);

    /// <summary>A wslc.exe start info for <c>wslc exec -i</c>: a program run directly in the container, with stdin kept open.</summary>
    public static ProcessStartInfo ExecStartInfo(string container, IEnumerable<string> command, string? directory = null)
    {
        var start = NewStartInfo();
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("-i");
        if (directory is not null)
        {
            start.ArgumentList.Add("-w");
            start.ArgumentList.Add(directory);
        }
        start.ArgumentList.Add(container);
        foreach (var a in command) start.ArgumentList.Add(a);
        return start;
    }

    /// <summary>
    /// A path as the container sees it. Container paths (<c>/src/x.rs</c>)
    /// and relative paths pass, with backslashes made forward. A Windows path
    /// is null: projects live in the container's volumes, which Windows can't
    /// see, and Neoplex doesn't know the container's bind mounts.
    /// </summary>
    public static string? ToContainerPath(string path)
    {
        var p = path.Replace('\\', '/');
        if (p.StartsWith('/') && !p.StartsWith("//", StringComparison.Ordinal)) return p;
        return Path.IsPathRooted(path) ? null : p;
    }

    private static ProcessStartInfo NewStartInfo() =>
        new(Executable ?? throw new WslcException("WSL containers are not installed (no wslc.exe; run wsl --update)"))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

    private static async Task<(int Code, string Output, string Error)> RunAsync(ProcessStartInfo start, TimeSpan timeout, CancellationToken cancel)
    {
        using var process = Process.Start(start) ?? throw new WslcException("could not start wslc.exe");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(cancel);
        var error = process.StandardError.ReadToEndAsync(cancel);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new WslcException($"wslc.exe did not answer within {timeout.TotalSeconds:0}s");
        }
        return (process.ExitCode, await output, await error);
    }

    internal static string FirstLine(string text) =>
        text.Replace("\0", "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "no output";
}

/// <summary>
/// Reaches a server inside a container through the Lua relay
/// (Sources/NeoplexCore/Lua/relay.lua) run by the container's own nvim over
/// <c>wslc exec -i</c>. Nothing is installed in the container: the script is
/// passed on the command line.
/// </summary>
public static class WslcRelay
{
    /// <summary>Relay exit codes (see relay.lua).</summary>
    public const int ExitCantConnect = 2, ExitStillListening = 3;

    private static readonly Lazy<string> EncodedScript =
        new(() => Convert.ToBase64String(Encoding.UTF8.GetBytes(LuaScripts.Relay)));

    /// <summary>The nvim arguments that run the relay to <paramref name="socket"/>.</summary>
    public static IReadOnlyList<string> Arguments(string socket, TimeSpan retry) =>
    [
        "--clean", "--headless",
        // Base64, so no shell or Lua quoting can break the script or the address.
        "--cmd",
        $"lua loadstring(vim.base64.decode('{EncodedScript.Value}'), 'relay.lua')"
            + $"(vim.base64.decode('{Convert.ToBase64String(Encoding.UTF8.GetBytes(socket))}'), {(long)retry.TotalMilliseconds})",
    ];

    /// <summary>
    /// Starts the relay and waits until it has connected. Throws
    /// <see cref="NvimTransport.ConnectException"/> with the relay's reason when it can't.
    /// </summary>
    public static async Task<ProcessStream> ConnectAsync(NvimAddress.Wslc address, TimeSpan retry, CancellationToken cancel = default)
    {
        if (address.Path.Length == 0)
            throw new NvimTransport.ConnectException($"{address}: no socket path after the container");
        try
        {
            await Wslc.EnsureRunningAsync(address.Container);
        }
        catch (Wslc.WslcException e)
        {
            throw new NvimTransport.ConnectException($"{address}: {e.Message}", e);
        }

        var stream = ProcessStream.Start(Wslc.NvimStartInfo(address.Container, Arguments(address.Path, retry)));
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(retry + Wslc.StartTimeout);
            var first = new byte[1];
            int n;
            try
            {
                n = await stream.ReadAsync(first, limit.Token);
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new NvimTransport.ConnectException($"{address}: the relay did not connect within {(retry + Wslc.StartTimeout).TotalSeconds:0}s");
            }
            if (n == 1 && first[0] == (byte)'K') return stream;
            var code = await stream.WaitForExitAsync(TimeSpan.FromSeconds(2));
            var reason = Wslc.FirstLine(stream.ErrorText);
            // Not the relay's own answer: the container may have stopped since it was checked.
            if (code != ExitCantConnect) Wslc.Forget(address.Container);
            throw new NvimTransport.ConnectException(
                code == ExitCantConnect ? $"{address}: {reason.Replace("neoplex relay: ", "")}"
                : $"{address}: the relay stopped before connecting (exit code {code?.ToString() ?? "?"}): {reason}");
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }
}
