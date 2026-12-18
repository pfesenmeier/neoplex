using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Neoplex.Core.MsgPack;

namespace Neoplex.Core.Nvim;

/// <summary>
/// nvim in a WSL distro (docs/design/hosts.md). Started through wsl.exe with
/// the login shell's environment, so nvim installed in <c>~/.local/bin</c>, by
/// mise and so on is found. Servers are reached through the Lua relay, run by
/// the distro's own nvim over wsl.exe's stdio. Nothing is installed in the distro.
/// </summary>
/// <remarks>
/// WSL stops a distro about 15 s after its last <c>wsl.exe</c> process ends,
/// which would kill servers left running there. <see cref="KeepAlive"/> holds
/// one cheap wsl.exe while Neoplex knows of a live server in the distro. It
/// ends with Neoplex, so a detached WSL server doesn't outlive Neoplex.
/// </remarks>
public sealed class WslHost : INvimHost
{
    /// <summary>Relay exit codes (see relay.lua).</summary>
    public const int ExitCantConnect = 2, ExitStillListening = 3;

    public string Distro { get; }

    internal WslHost(string distro)
    {
        Distro = distro;
        Id = HostId.Wsl(distro);
    }

    public HostId Id { get; }
    public string Label => Distro;
    public bool Available => WslExe.Executable is not null;
    public bool WindowsPaths => false;

    // MARK: Starting

    public async Task<ProcessStartInfo> EmbedStartInfoAsync(string? nvim, IReadOnlyList<string> arguments, string? folder, IReadOnlyList<string> pathPrefix)
    {
        var login = await WslExe.LoginAsync(Distro);
        if (!string.IsNullOrEmpty(nvim)) login = login with { Nvim = nvim };
        return WslExe.NvimStartInfo(Distro, login, arguments, string.IsNullOrEmpty(folder) ? null : FromWindowsPath(folder));
    }

    public async Task<string?> FindNvimAsync()
    {
        try { return (await WslExe.LoginAsync(Distro)).Nvim; }
        catch (HostException) { return null; }
    }

    // MARK: Reaching

    public bool Owns(NvimAddress address) =>
        address is NvimAddress.Wsl w && w.Distro.Equals(Distro, StringComparison.OrdinalIgnoreCase);

    private static readonly Lazy<string> EncodedRelay =
        new(() => Convert.ToBase64String(Encoding.UTF8.GetBytes(LuaScripts.Relay)));

    /// <summary>The nvim arguments that run the relay to <paramref name="address"/> (a socket path or host:port).</summary>
    public static IReadOnlyList<string> RelayArguments(string address, TimeSpan retry) =>
    [
        "--clean", "--headless",
        // Base64, so no shell or Lua quoting can break the script or the address.
        "--cmd",
        $"lua loadstring(vim.base64.decode('{EncodedRelay.Value}'), 'relay.lua')"
            + $"(vim.base64.decode('{Convert.ToBase64String(Encoding.UTF8.GetBytes(address))}'), {(long)retry.TotalMilliseconds})",
    ];

    /// <summary>Starts the relay in the distro and waits until it has connected.</summary>
    public async Task<Stream> ConnectAsync(NvimAddress address, TimeSpan retry, CancellationToken cancel = default)
    {
        if (address is not NvimAddress.Wsl { Path.Length: > 0 } wsl)
            throw new NvimTransport.ConnectException($"{address}: not a socket in {Distro}");
        WslExe.Login login;
        try
        {
            login = await WslExe.LoginAsync(Distro);
        }
        catch (HostException e)
        {
            throw new NvimTransport.ConnectException($"{address}: {e.Message}", e);
        }
        return await RelayAsync(ProcessStream.Start(WslExe.NvimStartInfo(Distro, login, RelayArguments(wsl.Path, retry))),
            address.Text, retry + WslExe.StartTimeout, cancel);
    }

    /// <summary>
    /// Waits for a relay's "K". Throws <see cref="NvimTransport.ConnectException"/>
    /// with the relay's reason when it stops first. Shared with the pipe bridge.
    /// </summary>
    internal static async Task<ProcessStream> RelayAsync(ProcessStream stream, string address, TimeSpan limit, CancellationToken cancel)
    {
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            wait.CancelAfter(limit);
            var first = new byte[1];
            int n;
            try
            {
                n = await stream.ReadAsync(first, wait.Token);
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new NvimTransport.ConnectException($"{address}: the relay did not connect within {limit.TotalSeconds:0}s");
            }
            if (n == 1 && first[0] == (byte)'K') return stream;
            var code = await stream.WaitForExitAsync(TimeSpan.FromSeconds(2));
            var reason = WslExe.FirstLine(stream.ErrorText);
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

    public async Task<List<KnownServer>> DiscoverAsync(CancellationToken cancel = default)
    {
        try
        {
            return [.. (await WslExe.ServersAsync(Distro, cancel))
                .Select(s => s with { Address = NvimAddress.ForWsl(Distro, s.Address) })];
        }
        catch (HostException)
        {
            return [];
        }
    }

    // MARK: Paths

    public string? FromWindowsPath(string path) => WslExe.ToLinuxPath(path, Distro);

    /// <summary><c>/mnt/c/x</c> is <c>C:\x</c>; any other absolute path is under <c>\\wsl.localhost\distro</c>.</summary>
    public string? ToWindowsPath(string path)
    {
        if (!path.StartsWith('/')) return null;
        if (path.Length >= 6 && path.StartsWith("/mnt/", StringComparison.Ordinal) && char.IsAsciiLetterLower(path[5])
            && (path.Length == 6 || path[6] == '/'))
            return $"{char.ToUpperInvariant(path[5])}:\\{path[Math.Min(7, path.Length)..].Replace('/', '\\')}";
        return $@"\\wsl.localhost\{Distro}{path.Replace('/', '\\')}";
    }

    public Task<string?> HomeAsync() => WslExe.HomeAsync(Distro);

    public Task<List<string>?> DirectoriesAsync(string folder, CancellationToken cancel = default) =>
        WslExe.DirectoriesAsync(Distro, folder, cancel);

    // MARK: Keeping the distro up

    private readonly Lock _keepAliveGate = new();
    private Process? _keepAlive;

    /// <summary>
    /// Holds a wsl.exe running <c>cat</c> on a pipe from Neoplex, or lets it
    /// go. The pipe closes when Neoplex exits, however it exits, so the holder
    /// never outlives it.
    /// </summary>
    public void KeepAlive(bool on)
    {
        lock (_keepAliveGate)
        {
            if (on && _keepAlive is { HasExited: false }) return;
            if (!on)
            {
                if (_keepAlive is not { } running) return;
                _keepAlive = null;
                try
                {
                    running.StandardInput.Close();
                    if (!running.WaitForExit(1000)) running.Kill(entireProcessTree: true);
                }
                catch (Exception e) when (e is InvalidOperationException or IOException) { }
                running.Dispose();
                return;
            }
            if (WslExe.Executable is null) return;
            var start = WslExe.DistroStartInfo(Distro);
            foreach (var a in new[] { "sh", "-c", "exec cat >/dev/null" }) start.ArgumentList.Add(a);
            try
            {
                _keepAlive = Process.Start(start);
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                _keepAlive = null;
            }
        }
    }

    public bool IsKeptAlive
    {
        get { lock (_keepAliveGate) return _keepAlive is { HasExited: false }; }
    }

    public override string ToString() => Id.ToString();
}

/// <summary>
/// wsl.exe itself: listing distros, the login shell's environment, starting
/// programs in a distro, and wslpath's rules. Private plumbing of <see cref="WslHost"/>.
/// </summary>
internal static class WslExe
{
    /// <summary>The wsl.exe in System32. Null when WSL is not installed.</summary>
    public static string? Executable { get; } =
        Path.Combine(Environment.SystemDirectory, "wsl.exe") is var path && File.Exists(path) ? path : null;

    /// <summary>How long to wait for wsl.exe: a stopped distro boots the VM first.</summary>
    public static TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>The installed distros (or with <paramref name="running"/>, the running ones), the default first.</summary>
    public static async Task<List<string>> ListDistrosAsync(bool running = false, CancellationToken cancel = default)
    {
        if (Executable is null) return [];
        var start = NewStartInfo();
        start.ArgumentList.Add("--list");
        if (running) start.ArgumentList.Add("--running");
        start.ArgumentList.Add("--quiet");
        // wsl.exe writes its own output as UTF-16LE whatever the console code page is.
        start.StandardOutputEncoding = Encoding.Unicode;
        var (code, output, _) = await RunAsync(start, StartTimeout, cancel);
        return code == 0 ? ParseDistroList(output) : [];
    }

    /// <summary>Reads <c>wsl --list --quiet</c>: one name per line, maybe with a BOM or NULs.</summary>
    public static List<string> ParseDistroList(string output) =>
        output.Replace("\0", "").Split('\n')
            .Select(line => line.Trim().Trim('\uFEFF'))
            .Where(line => line.Length > 0)
            .ToList();

    /// <summary>What the user's login shell in a distro has: where nvim is, and the environment to run it with.</summary>
    /// <param name="Nvim">The absolute path of nvim on the login shell's PATH.</param>
    /// <param name="Environment">
    /// The variables the login shell sets or changes compared with what
    /// wsl.exe gives a program it runs directly. Only the difference, so the
    /// command line stays short and per-session ones like WSL_INTEROP stay fresh.
    /// </param>
    public sealed record Login(string Nvim, IReadOnlyList<(string Key, string Value)> Environment);

    private static readonly ConcurrentDictionary<string, Task<Login>> Logins = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The login shell's view of <paramref name="distro"/>, asked once per distro; a failure is asked again next time.</summary>
    public static Task<Login> LoginAsync(string distro)
    {
        var task = Logins.GetOrAdd(distro, d => LoginUncachedAsync(d));
        task.ContinueWith(t => Logins.TryRemove(new(distro, task)), TaskContinuationOptions.NotOnRanToCompletion);
        return task;
    }

    private const string BaseMarker = "__NEOPLEX_BASE__", Marker = "__NEOPLEX_NVIM__", EnvMarker = "__NEOPLEX_ENV__";

    /// <summary>Variables that belong to one shell or one wsl.exe session, never passed on.</summary>
    private static readonly HashSet<string> Volatile = ["PWD", "OLDPWD", "SHLVL", "_", "WSL_INTEROP", "PS1", "PS2", "PROMPT_COMMAND"];

    private static async Task<Login> LoginUncachedAsync(string distro)
    {
        var start = DistroStartInfo(distro);
        // Print the environment wsl.exe gives a program, then run the login shell
        // for nvim's path and its own environment. -i as well as -l: mise, nvm and
        // similar tools often add to PATH only in the rc file. The markers skip
        // anything the profile prints. The login shell's script is passed as $1,
        // so it needs no quoting, and it uses nothing fish lacks.
        start.ArgumentList.Add("sh");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(
            $"printf '%s\\0' {BaseMarker}; env -0; "
            + "shell=\"${SHELL:-$(getent passwd \"$(id -un)\" | cut -d: -f7)}\"; "
            + "exec \"${shell:-/bin/sh}\" -l -i -c \"$1\"");
        start.ArgumentList.Add("sh");
        start.ArgumentList.Add($"printf '%s\\n' {Marker}; command -v nvim; printf '%s\\n' {EnvMarker}; env -0");
        var (code, output, error) = await RunAsync(start, StartTimeout, default);
        return ParseLogin(output)
            ?? throw new HostException(code == 0 || output.Contains(Marker)
                ? $"nvim is not installed in {distro} (not on the login shell's PATH)"
                : $"could not run the login shell in {distro}: {FirstLine(error)}");
    }

    /// <summary>Reads the login lookup's output. Null when it found no nvim.</summary>
    public static Login? ParseLogin(string output)
    {
        if (ParseNvimLookup(output) is not { } nvim) return null;
        int marker = output.LastIndexOf(Marker, StringComparison.Ordinal);
        int baseAt = output.IndexOf(BaseMarker + "\0", StringComparison.Ordinal);
        var baseEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        if (baseAt >= 0 && baseAt < marker)
        {
            // The last field before the marker is whatever the profile printed.
            foreach (var (k, v) in EnvFields(output[(baseAt + BaseMarker.Length + 1)..marker], dropLast: true))
                baseEnv[k] = v;
        }
        int envAt = output.IndexOf(EnvMarker, marker, StringComparison.Ordinal);
        var login = envAt < 0 ? [] : EnvFields(output[(envAt + EnvMarker.Length)..].TrimStart('\r', '\n'), dropLast: false);
        var changed = login
            .Where(kv => !Volatile.Contains(kv.Key) && !kv.Value.Contains('\n')
                && !(baseEnv.TryGetValue(kv.Key, out var old) && old == kv.Value))
            .ToList();
        return new Login(nvim, changed);
    }

    private static IEnumerable<(string Key, string Value)> EnvFields(string text, bool dropLast)
    {
        var fields = text.Split('\0');
        if (dropLast) fields = fields[..^1];
        foreach (var field in fields)
        {
            int eq = field.IndexOf('=');
            if (eq > 0) yield return (field[..eq], field[(eq + 1)..]);
        }
    }

    /// <summary>The path after the marker line, if the lookup found one.</summary>
    public static string? ParseNvimLookup(string output)
    {
        int at = output.LastIndexOf(Marker, StringComparison.Ordinal);
        if (at < 0) return null;
        var rest = output[(at + Marker.Length)..];
        if (rest.IndexOf(EnvMarker, StringComparison.Ordinal) is var end and >= 0) rest = rest[..end];
        return rest.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith('/'));
    }

    /// <summary>
    /// A wsl.exe start info that runs nvim with <paramref name="arguments"/>
    /// with the login environment, in <paramref name="directory"/> (a Linux
    /// path, or null for home).
    /// </summary>
    public static ProcessStartInfo NvimStartInfo(string distro, Login login, IEnumerable<string> arguments, string? directory = null)
    {
        var start = DistroStartInfo(distro, directory);
        // env sets the variables and runs nvim, so no shell starts.
        start.ArgumentList.Add("/usr/bin/env");
        foreach (var (k, v) in login.Environment) start.ArgumentList.Add($"{k}={v}");
        start.ArgumentList.Add(login.Nvim);
        foreach (var a in arguments) start.ArgumentList.Add(a);
        return start;
    }

    /// <summary>
    /// A Windows path as <paramref name="distro"/> sees it, by wslpath's rules
    /// with the default automount root: <c>C:\src\x.rs</c> is
    /// <c>/mnt/c/src/x.rs</c>, and <c>\\wsl.localhost\Ubuntu\home\me</c> (or
    /// <c>\\wsl$\…</c>) is <c>/home/me</c> in Ubuntu. Linux and relative paths
    /// pass. Null for a path the distro can't reach, like another share.
    /// </summary>
    public static string? ToLinuxPath(string path, string distro)
    {
        var p = path.Replace('\\', '/');
        if (p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':' && (p.Length == 2 || p[2] == '/'))
            return $"/mnt/{char.ToLowerInvariant(p[0])}{(p.Length == 2 ? "/" : p[2..])}";
        if (p.StartsWith("//", StringComparison.Ordinal))
        {
            var parts = p[2..].Split('/', 3);
            if (parts.Length >= 2
                && (parts[0].Equals("wsl.localhost", StringComparison.OrdinalIgnoreCase) || parts[0].Equals("wsl$", StringComparison.OrdinalIgnoreCase))
                && parts[1].Equals(distro, StringComparison.OrdinalIgnoreCase))
                return "/" + (parts.Length == 3 ? parts[2] : "");
            return null;
        }
        return p;
    }

    /// <summary>A wsl.exe start info that runs a program directly (<c>--exec</c>, no shell) in a distro, in home by default.</summary>
    public static ProcessStartInfo DistroStartInfo(string distro, string? directory = null)
    {
        var start = NewStartInfo();
        start.ArgumentList.Add("--distribution");
        start.ArgumentList.Add(distro);
        start.ArgumentList.Add("--cd");
        start.ArgumentList.Add(directory ?? "~");
        start.ArgumentList.Add("--exec");
        return start;
    }

    private static readonly ConcurrentDictionary<string, string> Homes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The distro user's home folder, asked once. Null if the distro doesn't answer.</summary>
    public static async Task<string?> HomeAsync(string distro)
    {
        if (Homes.TryGetValue(distro, out var home)) return home;
        var start = DistroStartInfo(distro);
        foreach (var a in new[] { "sh", "-c", "printf %s \"$HOME\"" }) start.ArgumentList.Add(a);
        try
        {
            var (code, output, _) = await RunAsync(start, StartTimeout, default);
            if (code != 0 || output.Trim() is not { Length: > 0 } found) return null;
            return Homes[distro] = found.Trim();
        }
        catch (HostException)
        {
            return null;
        }
    }

    /// <summary>
    /// The folders directly inside <paramref name="directory"/>, as full paths
    /// sorted by name; null when it isn't a folder or the distro doesn't answer.
    /// </summary>
    public static async Task<List<string>?> DirectoriesAsync(string distro, string directory, CancellationToken cancel = default)
    {
        const string script = "[ -d \"$1\" ] || exit 3; find \"$1\" -mindepth 1 -maxdepth 1 -type d 2>/dev/null | sort | head -n 500";
        try
        {
            var start = DistroStartInfo(distro);
            foreach (var a in new[] { "sh", "-c", script, "sh", directory }) start.ArgumentList.Add(a);
            var (code, output, _) = await RunAsync(start, StartTimeout, cancel);
            if (code != 0) return null;
            return [.. output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0)];
        }
        catch (HostException)
        {
            return null;
        }
    }

    /// <summary>
    /// Every nvim server in the distro but the one asking, each with its
    /// identity, addresses as the distro writes them. One headless nvim finds
    /// the sockets the way nvim's own <c>serverlist({peer = true})</c> does and
    /// asks each for Lua/identity.lua, so it costs one wsl.exe however many
    /// servers there are. Bridge sockets (<c>…/neoplex/…</c>) are skipped:
    /// they are Windows servers, and probing them would start a relay each.
    /// </summary>
    public static async Task<List<KnownServer>> ServersAsync(string distro, CancellationToken cancel = default)
    {
        var login = await LoginAsync(distro);
        var identity = Convert.ToBase64String(Encoding.UTF8.GetBytes(LuaScripts.Identity));
        // Base64 both ways, so no quoting breaks the script and stdout stays plain text.
        var lua = "local id = vim.base64.decode('" + identity + "') "
            + "local own = {} for _, a in ipairs(vim.fn.serverlist()) do own[a] = true end "
            + "local root = vim.fs.normalize(vim.fn.stdpath('run') .. '/..') "
            + "local socks = vim.fs.find(function(name) return name:match('nvim') ~= nil end, {path = root, type = 'socket', limit = math.huge}) "
            + "local out = {} "
            + "for _, s in ipairs(socks) do "
            + "if not own[s] and not s:find('/neoplex/', 1, true) then "
            + "local ok, ch = pcall(vim.fn.sockconnect, 'pipe', s, {rpc = true}) "
            + "if ok and ch > 0 then "
            + "local good, info = pcall(vim.rpcrequest, ch, 'nvim_exec_lua', id, {}) "
            + "if good and type(info) == 'table' then table.insert(out, {addr = s, pid = info.pid, active = info.active, identity = info}) end "
            + "pcall(vim.fn.chanclose, ch) end end end "
            + "io.stdout:write(vim.base64.encode(vim.mpack.encode(out)) .. '\\n') io.stdout:flush() os.exit(0)";
        var start = NvimStartInfo(distro, login, ["--clean", "--headless", "--cmd", "lua " + lua]);
        var (code, output, error) = await RunAsync(start, TimeSpan.FromSeconds(10), cancel);
        if (code != 0) throw new HostException($"listing servers in {distro} failed: {FirstLine(error)}");
        return ParseServers(output);
    }

    /// <summary>Reads what <see cref="ServersAsync"/>'s script prints: base64 of a msgpack array of server entries.</summary>
    public static List<KnownServer> ParseServers(string output)
    {
        var line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
        if (line is null) return [];
        MsgPackValue list;
        try { list = MsgPackReader.Decode(Convert.FromBase64String(line)); }
        catch (FormatException) { return []; }
        var servers = new List<KnownServer>();
        foreach (var item in list.ArrayValue ?? [])
        {
            if (item["addr"]?.StringValue is not string address) continue;
            var identity = item["identity"] is { } id ? ServerIdentity.Parse(id) : null;
            servers.Add(new KnownServer(address, item["pid"]?.IntValue, item["active"]?.Int64Value ?? 0, Identity: identity));
        }
        return ServerDiscovery.Sorted(servers);
    }

    public static ProcessStartInfo NewStartInfo() =>
        new(Executable ?? throw new HostException("WSL is not installed"))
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
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new HostException("could not start wsl.exe");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new HostException("could not start wsl.exe: " + e.Message, e);
        }
        using var _ = process;
        // Nothing to say on stdin; an interactive shell would otherwise wait on it.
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
            throw new HostException($"wsl.exe did not answer within {timeout.TotalSeconds:0}s");
        }
        return (process.ExitCode, await output, await error);
    }

    internal static string FirstLine(string text) =>
        text.Replace("\0", "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "no output";
}
