using System.Diagnostics;
using System.Net;
using Neoplex.Core.MsgPack;
using Neoplex.Core.Redraw;
using Neoplex.Core.Replay;
using Neoplex.Core.Rpc;

namespace Neoplex.Core.Nvim;

public readonly record struct NvimVersion(int Major, int Minor, int Patch, bool Prerelease) : IComparable<NvimVersion>
{
    /// <summary>The oldest nvim Neoplex attaches to (open-questions.md #1).</summary>
    public static readonly NvimVersion Minimum = new(0, 13, 0, true);

    /// <summary>Reads <c>version</c> from the result of nvim_get_api_info.</summary>
    public static NvimVersion? FromApiInfo(MsgPackValue apiInfo)
    {
        var v = apiInfo[1]?["version"];
        if (v?["major"]?.IntValue is not int major || v["minor"]?.IntValue is not int minor || v["patch"]?.IntValue is not int patch)
            return null;
        return new NvimVersion(major, minor, patch, v["prerelease"]?.BoolValue ?? false);
    }

    /// <summary>Prereleases count as the release they lead to (nightly 0.13.0-dev is 0.13.0).</summary>
    public int CompareTo(NvimVersion other) =>
        (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));

    public override string ToString() => $"{Major}.{Minor}.{Patch}{(Prerelease ? "-dev" : "")}";
}

/// <summary>How a connection to nvim ended.</summary>
public abstract record Disconnect
{
    /// <summary>
    /// The server process ended. For a child the code is its exit code; for a
    /// server reached over a pipe or socket it is <c>v:exiting</c>.
    /// </summary>
    public sealed record Exited(int Code) : Disconnect
    {
        public override string ToString() => Code == 0 ? "nvim exited" : $"nvim exited with code {Code}";
    }

    /// <summary>The channel closed and the server is still running (<c>:detach</c>).</summary>
    public sealed record Detached : Disconnect
    {
        public override string ToString() => "detached from nvim";
    }

    /// <summary>
    /// The channel closed and the server is gone without saying it was
    /// exiting, or can't be checked (a remote server).
    /// </summary>
    public sealed record Lost : Disconnect
    {
        public override string ToString() => "lost the connection to nvim";
    }

    /// <summary>True for <c>:q</c>, <c>:qa</c> and <c>:detach</c>.</summary>
    public bool IsClean => this is Exited { Code: 0 } or Detached;
}

/// <summary>
/// One connection to nvim, turned into typed redraw batches: an
/// <c>nvim --embed</c> child over stdio, or a running server over its pipe
/// or socket. <see cref="NvimSession"/> replaces one client with the next on
/// <c>:restart</c> and <c>:connect</c>.
/// </summary>
/// <remarks>
/// Events arrive in order on the rpc reader thread, which is the "model
/// thread" of docs/architecture.md: apply a batch to the model there and
/// hand the renderer a snapshot. <see cref="Closed"/> comes last, from
/// another thread, once the reader has stopped.
/// </remarks>
public sealed class NvimClient : IDisposable
{
    public sealed record Options
    {
        /// <summary>The nvim to spawn with --embed. Unused when <see cref="Server"/> is set.</summary>
        public string? Executable { get; init; }
        /// <summary>Attach to the server at this address instead of spawning nvim.</summary>
        public string? Server { get; init; }
        /// <summary>
        /// Spawn nvim in this WSL container instead of on Windows, over
        /// <c>wslc exec -i</c>'s stdio, with the image's environment. Files
        /// and the working directory must be container paths; Windows paths
        /// are dropped with a message. With <see cref="Server"/> set, nothing
        /// is spawned: it only says the server runs in this container.
        /// </summary>
        public string? Container { get; init; }
        /// <summary>
        /// Give a server started in <see cref="Container"/> a free port the
        /// container publishes (<c>--listen 0.0.0.0:port</c>), so its address
        /// is <c>127.0.0.1:port</c> on Windows and any client, nvim.exe's
        /// <c>:connect</c> included, can reach it. It keeps its default Unix
        /// socket too. With no free published port, or when false, the Unix
        /// socket is its address, reached as <c>wslc://container/path</c>.
        /// </summary>
        public bool ContainerTcp { get; init; } = true;
        public IReadOnlyList<string> Files { get; init; } = [];
        public string? WorkingDirectory { get; init; }
        public int Columns { get; init; } = 80;
        public int Rows { get; init; } = 24;
        /// <summary>Extra arguments for nvim, before the file list (tests use --clean).</summary>
        public IReadOnlyList<string> ExtraArguments { get; init; } = [];
        /// <summary>Attach to an nvim older than <see cref="NvimVersion.Minimum"/> anyway, for development.</summary>
        public bool AllowOlderNvim { get; init; }
        /// <summary>Records every byte, in the Mac app's format. Ignored when <see cref="Recorder"/> is set.</summary>
        public string? RecordPath { get; init; }
        /// <summary>A recording shared by every connection of a session. Not closed by the client.</summary>
        public RecordingWriter? Recorder { get; init; }
        /// <summary>
        /// Directories put in front of nvim's PATH. The app passes its bundled ConPTY here,
        /// so :terminal uses it without touching the nvim install (docs/windows.md, ConPTY).
        /// </summary>
        public IReadOnlyList<string> PathPrefix { get; init; } = [];
        /// <summary>
        /// Install <see cref="ClipboardProvider"/> before attaching. Set
        /// <see cref="RequestHandler"/> to answer its requests.
        /// </summary>
        public bool InstallClipboard { get; init; }
        /// <summary>
        /// Channel properties to set with nvim_chan_set before attaching: the
        /// <c>restart</c> event's config, or <c>addr</c> after <c>:connect</c>.
        /// </summary>
        public IReadOnlyList<(string Key, MsgPackValue Value)> ChanConfig { get; init; } = [];
        /// <summary>How long to keep retrying a pipe or socket that isn't listening yet.</summary>
        public TimeSpan ConnectRetry { get; init; } = TimeSpan.Zero;
        /// <summary>Attach with <c>ext_tabline</c>: nvim stops drawing its tabline row and sends <c>tabline_update</c> instead.</summary>
        public bool ExtTabline { get; init; }
        /// <summary>Attach with <c>ext_popupmenu</c>: nvim stops drawing its popup menu and sends <c>popupmenu_show</c> instead.</summary>
        public bool ExtPopupmenu { get; init; }
        /// <summary>Attach with <c>ext_cmdline</c>: nvim stops drawing the command line and sends <c>cmdline_show</c> instead.</summary>
        public bool ExtCmdline { get; init; }
        /// <summary>
        /// Attach with <c>ext_messages</c>: nvim stops drawing messages and sends <c>msg_show</c> instead.
        /// It turns on <c>ext_cmdline</c> too. Also watches for noice.nvim or ui2 drawing them (<see cref="MessagesOwner"/>).
        /// </summary>
        public bool ExtMessages { get; init; }
        /// <summary>
        /// Attach with <c>ext_multigrid</c>: each window gets its own grid, placed
        /// with <c>win_pos</c>, and <c>win_viewport</c> says how far it scrolled.
        /// </summary>
        public bool ExtMultigrid { get; init; }
    }

    public sealed class StartException(string message, Exception? inner = null) : Exception(message, inner);

    /// <summary>What the server said about itself while attaching.</summary>
    /// <param name="Servername"><c>v:servername</c>: the address other clients reach it at.</param>
    /// <param name="InContainer">Reached through a WSL container: its pids are Linux pids, not ones to look up on Windows.</param>
    public sealed record ServerInfo(int Pid, string Hostname, string Servername, bool InContainer = false)
    {
        /// <summary>True when the server runs on this machine, so its pid can be checked.</summary>
        public bool IsLocal => !InContainer && Hostname.Equals(LocalHostname, StringComparison.OrdinalIgnoreCase);
    }

    public Options Settings { get; }
    /// <summary>The rpc channel. Available once StartAsync has spawned or connected.</summary>
    public RpcConnection Rpc => _rpc ?? throw new InvalidOperationException("not started");
    public NvimVersion? Version { get; private set; }
    public long? ChannelId { get; private set; }
    /// <summary>Known once StartAsync succeeded.</summary>
    public ServerInfo? Info { get; private set; }
    /// <summary>The server's cwd and repo: read while attaching, then updated whenever its cwd changes.</summary>
    public ServerIdentity? Identity { get; private set; }
    /// <summary>The address other clients can reach this server at, once attached.</summary>
    public string? Address => Settings.Server ?? (Info?.Servername is { } name ? Qualify(name) : null);
    /// <summary>True for an embedded child, false for a server reached by address.</summary>
    public bool IsChild => Settings.Server is null;

    /// <summary>An address this server reported, made reachable from Windows (see <see cref="NvimAddress.Qualify"/>).</summary>
    public string Qualify(string reported) =>
        NvimAddress.Qualify(reported, Container is { } c ? $"wslc://{c}/" : null);

    /// <summary>One complete redraw batch, ending with flush. Raised on the reader thread.</summary>
    public event Action<List<RedrawEvent>>? Redraw;
    /// <summary>Any notification other than redraw. Raised on the reader thread.</summary>
    public event Action<string, IReadOnlyList<MsgPackValue>>? OtherNotification;
    /// <summary>A line nvim wrote to stderr.</summary>
    public event Action<string>? Stderr;
    /// <summary><c>:restart</c>: attach to the address once this connection closes. On the reader thread.</summary>
    public event Action<string, MsgPackValue>? Restart;
    /// <summary><c>:connect</c>: nvim has detached this UI; attach to the address. On the reader thread.</summary>
    public event Action<string>? Connect;
    /// <summary>The connection ended. Always the last event.</summary>
    public event Action<Disconnect>? Closed;
    /// <summary><see cref="Identity"/> changed after attaching. On the reader thread.</summary>
    public event Action<ServerIdentity>? IdentityChanged;

    /// <summary>Sent from a DirChanged autocmd with the server's new identity (Lua/identity.lua).</summary>
    public const string IdentityMethod = "neoplex.identity";

    /// <summary>Sent from the server's VimLeave, so a close after it is an exit and not a crash.</summary>
    public const string LeavingMethod = "neoplex.leaving";
    /// <summary>Sent from the server's UILeave for this UI (:detach, :connect).</summary>
    public const string DetachedMethod = "neoplex.detached";
    /// <summary>Sent by Lua/run.lua when a command started by <see cref="RunAsync"/> ends.</summary>
    public const string RunMethod = "neoplex.run";
    /// <summary>Sent by Lua/messages.lua when noice.nvim or ui2 starts or stops drawing messages.</summary>
    public const string MessagesOwnerMethod = "neoplex.messages_owner";

    /// <summary>
    /// What inside nvim draws messages and the cmdline: "noice", "ui2", or empty when
    /// nothing does and the app should. Only watched with <see cref="Options.ExtMessages"/>.
    /// </summary>
    public string MessagesOwner { get; private set; } = "";
    /// <summary><see cref="MessagesOwner"/> changed. On the reader thread.</summary>
    public event Action<string>? MessagesOwnerChanged;

    /// <summary>Commands started by <see cref="RunAsync"/>, by request id, until their result comes.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, TaskCompletionSource<CommandResult>> _runs = new();
    private long _nextRun;

    /// <summary>How long a container child gets to close the channel itself after letting this UI go.</summary>
    private static readonly TimeSpan DetachGrace = TimeSpan.FromMilliseconds(300);

    private Process? _process;
    /// <summary>Set when this client ended a container child's connection itself after its detach notice.</summary>
    private volatile bool _detachedHere;
    private readonly RecordingWriter? _recorder;
    private readonly bool _ownsRecorder;
    private readonly RedrawBatcher _batcher = new();
    private RpcConnection? _rpc;
    private Stream? _stream;
    /// <summary><c>v:exiting</c> from the server's VimLeave, or NotLeaving until it gets that far.</summary>
    private int _leaving = NotLeaving;
    private const int NotLeaving = int.MinValue;

    public NvimClient(Options options)
    {
        Settings = options;
        if (options.Recorder is { } shared) _recorder = shared;
        else if (options.RecordPath is { } path)
        {
            _recorder = new RecordingWriter(path);
            _ownsRecorder = true;
        }
        if (options.Server is not null || options.Container is not null) return;

        var executable = options.Executable ?? throw new ArgumentException("NvimClient.Options needs an Executable, a Container or a Server");
        var psi = new ProcessStartInfo(executable)
        {
            WorkingDirectory = options.WorkingDirectory ?? Environment.CurrentDirectory,
        };
        foreach (var a in EmbedArguments(options.Files)) psi.ArgumentList.Add(a);
        if (options.PathPrefix.Count > 0)
            psi.Environment["PATH"] = string.Join(Path.PathSeparator, [.. options.PathPrefix, Environment.GetEnvironmentVariable("PATH") ?? ""]);
        _process = MakeProcess(psi);
    }

    private List<string> EmbedArguments(IEnumerable<string> files, IReadOnlyList<string>? listen = null)
    {
        List<string> args = ["--embed", .. listen ?? [], .. Settings.ExtraArguments];
        var list = files.ToList();
        if (list.Count > 0) args = [.. args, "--", .. list];
        return args;
    }

    private Process MakeProcess(ProcessStartInfo psi)
    {
        psi.UseShellExecute = false;
        psi.RedirectStandardInput = psi.RedirectStandardOutput = psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.ErrorDataReceived += (_, e) => { if (e.Data is { } line) Stderr?.Invoke(line); };
        return process;
    }

    /// <summary>
    /// The wslc.exe process that runs nvim in <see cref="Options.Container"/>,
    /// starting the container first if it is stopped. Windows paths, which
    /// the container can't see, are dropped with a message on Stderr.
    /// </summary>
    private async Task<Process> MakeContainerProcessAsync(string container)
    {
        try
        {
            await Wslc.EnsureRunningAsync(container);
        }
        catch (Wslc.WslcException e)
        {
            throw new StartException(e.Message, e);
        }
        var files = new List<string>();
        foreach (var f in Settings.Files)
        {
            if (Wslc.ToContainerPath(f) is { } p) files.Add(p);
            else Stderr?.Invoke($"{f} is a Windows path, which container {container} can't see");
        }
        var directory = Settings.WorkingDirectory is { } wd ? Wslc.ToContainerPath(wd) : null;
        List<string> listen = [];
        if (Settings.ContainerTcp)
        {
            if (await Wslc.FreePortAsync(container) is int port)
                // 0.0.0.0: the port forward arrives on the container's own interface, not its
                // loopback. serverstart() keeps the default Unix socket for clients in the container.
                listen = ["--listen", $"0.0.0.0:{port}", "--cmd", "call serverstart()"];
            else
                Stderr?.Invoke($"container {container} publishes no free port (wslc run -p 127.0.0.1:7700-7709:7700-7709), so only Neoplex can reach this server");
        }
        return MakeProcess(Wslc.NvimStartInfo(container, EmbedArguments(files, listen), directory));
    }

    /// <summary>
    /// Answers requests from nvim (the clipboard provider's) on the reader
    /// thread. Set it before <see cref="StartAsync"/>.
    /// </summary>
    public Func<string, IReadOnlyList<MsgPackValue>, MsgPackValue>? RequestHandler { get; set; }

    /// <summary>Spawns or connects, checks the version and attaches as a UI.</summary>
    public async Task<NvimVersion> StartAsync()
    {
        if (Settings.Server is null)
        {
            if (Settings.Container is { } container) _process = await MakeContainerProcessAsync(container);
            try
            {
                _process!.Start();
            }
            catch (Exception e)
            {
                throw new StartException($"could not start {_process!.StartInfo.FileName}: {e.Message}", e);
            }
            _process.BeginErrorReadLine();
            _recorder?.MarkConnection(Settings.Container is { } c ? $"embed wslc://{c}" : "embed");
            _rpc = new RpcConnection(_process.StandardOutput.BaseStream, _process.StandardInput.BaseStream, _recorder);
        }
        else
        {
            var server = Settings.Server!;
            // Mark first, so the bytes of this connection follow the marker.
            _recorder?.MarkConnection(server);
            try
            {
                _stream = await NvimTransport.ConnectAsync(NvimAddress.Parse(server), Settings.ConnectRetry);
            }
            catch (NvimTransport.ConnectException e)
            {
                throw new StartException(e.Message, e);
            }
            _rpc = new RpcConnection(_stream, _stream, _recorder);
        }

        _rpc.Notification += OnNotification;
        _rpc.RequestHandler = RequestHandler;
        _rpc.Closed += _ => Task.Run(OnClosedAsync);
        _rpc.Start();

        try
        {
            // Requests, not notifications: a server that is still starting holds
            // requests until it is ready, but may drop notifications.
            var apiInfo = await _rpc.RequestAsync("nvim_get_api_info");
            if (NvimVersion.FromApiInfo(apiInfo) is not NvimVersion version)
                throw new StartException("could not read the nvim version from nvim_get_api_info");
            Version = version;
            ChannelId = apiInfo[0]?.Int64Value;
            if (version.CompareTo(NvimVersion.Minimum) < 0 && !Settings.AllowOlderNvim)
                throw new StartException($"nvim {version} is too old; Neoplex needs {NvimVersion.Minimum} or newer");

            if (Settings.ChanConfig.Count > 0 && version.CompareTo(new NvimVersion(0, 13, 0, false)) >= 0)
            {
                var config = MsgPackValue.Map(Settings.ChanConfig.Select(c => new KeyValuePair<MsgPackValue, MsgPackValue>(c.Key, c.Value)).ToArray());
                await _rpc.RequestAsync("nvim_chan_set", 0, config);
            }
            await _rpc.RequestAsync("nvim_set_client_info",
                "neoplex",
                MsgPackValue.Map(("major", 0), ("minor", 1), ("patch", 0)),
                "ui",
                MsgPackValue.EmptyMap,
                MsgPackValue.Map(("platform", "windows")));
            var info = await _rpc.RequestAsync("nvim_exec_lua", LuaScripts.Attach, MsgPackValue.Array(ChannelId ?? 0));
            if (info[0]?.IntValue is int pid && info[1]?.StringValue is string host && info[2]?.StringValue is string name)
                Info = new ServerInfo(pid, host, name, InContainer: _stream is ProcessStream || Settings.Container is not null);
            try
            {
                var identity = await _rpc.RequestAsync("nvim_exec_lua", LuaScripts.Identity, MsgPackValue.Array(ChannelId ?? 0));
                Identity = ServerIdentity.Parse(identity);
            }
            catch (RpcException.Remote)
            {
                // The tab falls back to the address; nothing else depends on it.
            }
            // Before nvim_ui_attach, which is before an embedded nvim reads the
            // user's config, so a config that sets g:clipboard wins.
            if (Settings.InstallClipboard)
                await _rpc.RequestAsync("nvim_exec_lua", LuaScripts.Clipboard,
                    MsgPackValue.Array(ClipboardProvider.SetMethod, ClipboardProvider.GetMethod));
            if (Settings.ExtMessages)
                MessagesOwner = (await _rpc.RequestAsync("nvim_exec_lua", LuaScripts.Messages, MsgPackValue.Array(ChannelId ?? 0))).StringValue ?? "";
            await _rpc.RequestAsync("nvim_ui_attach", Settings.Columns, Settings.Rows, AttachOptions(Settings));
            return version;
        }
        catch (StartException)
        {
            Terminate();
            throw;
        }
        catch (RpcException.ConnectionClosed)
        {
            if (_process is null)
            {
                Terminate();
                throw new StartException("the server closed the connection during startup");
            }
            int? code = _process.WaitForExit(2000) ? _process.ExitCode : null;
            throw new StartException("nvim exited during startup" + (code is int c ? $" (exit code {c})" : ""));
        }
        catch (RpcException e)
        {
            Terminate();
            throw new StartException($"nvim did not start: {e.Message}", e);
        }
    }

    private void OnNotification(string method, IReadOnlyList<MsgPackValue> args)
    {
        if (method == LeavingMethod)
        {
            Volatile.Write(ref _leaving, args.Count > 0 ? args[0].IntValue ?? 0 : 0);
            return;
        }
        if (method == DetachedMethod)
        {
            // wslc.exe, like any exec client, may keep the Windows end of stdout
            // open while nvim runs, so a container child's channel may never close
            // on :detach. End it here unless nvim is exiting anyway. A native
            // child's channel closes by itself.
            if (Settings.Container is not null && _process is not null)
                _ = Task.Run(async () =>
                {
                    await Task.Delay(DetachGrace);
                    if (Volatile.Read(ref _leaving) != NotLeaving || _rpc is not { } rpc) return;
                    _detachedHere = true;
                    rpc.Abandon();
                });
            return;
        }
        if (method == RunMethod)
        {
            if (args.Count > 1 && args[0].Int64Value is long id && _runs.TryRemove(id, out var run))
                run.TrySetResult(new CommandResult(
                    args[1]["code"]?.IntValue ?? -1,
                    args[1]["stdout"]?.StringValue ?? "",
                    args[1]["stderr"]?.StringValue ?? ""));
            return;
        }
        if (method == IdentityMethod)
        {
            if (args.Count > 0 && ServerIdentity.Parse(args[0]) is { } identity)
            {
                Identity = identity;
                IdentityChanged?.Invoke(identity);
            }
            return;
        }
        if (method == MessagesOwnerMethod)
        {
            MessagesOwner = args.Count > 0 ? args[0].StringValue ?? "" : "";
            MessagesOwnerChanged?.Invoke(MessagesOwner);
            return;
        }
        if (method != "redraw")
        {
            OtherNotification?.Invoke(method, args);
            return;
        }
        foreach (var e in RedrawEvent.Decode(args))
        {
            // Lifecycle events come without a flush; pass them on at once.
            switch (e)
            {
                case RedrawEvent.Restart r:
                    Restart?.Invoke(r.Address, r.ChanConfig);
                    break;
                case RedrawEvent.Connect c:
                    Connect?.Invoke(c.Address);
                    break;
                default:
                    foreach (var batch in _batcher.Add([e])) Redraw?.Invoke(batch);
                    break;
            }
        }
    }

    /// <summary>
    /// Runs a command on the server with vim.system (Lua/run.lua), in
    /// <paramref name="folder"/>, without blocking nvim. Being the server's own
    /// process, it sees the server's paths and PATH, so it works the same in a
    /// container. A command that can't start comes back with code -1 and the reason.
    /// </summary>
    public async Task<CommandResult> RunAsync(IReadOnlyList<string> command, string folder, CancellationToken cancel = default)
    {
        if (_rpc is not { } rpc || ChannelId is not long chan) throw new RpcException.ConnectionClosed();
        long id = Interlocked.Increment(ref _nextRun);
        var result = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _runs[id] = result;
        try
        {
            var started = await rpc.RequestAsync("nvim_exec_lua", LuaScripts.Run,
                MsgPackValue.Array(chan, id, MsgPackValue.Array(command.Select(c => (MsgPackValue)c)), folder));
            if (started.StringValue is { } reason) return new CommandResult(-1, "", reason);
            return await result.Task.WaitAsync(cancel);
        }
        finally
        {
            _runs.TryRemove(id, out _);
        }
    }

    private async Task OnClosedAsync()
    {
        var disconnect = await ClassifyCloseAsync();
        foreach (var run in _runs.Values) run.TrySetException(new RpcException.ConnectionClosed());
        if (_ownsRecorder) _recorder?.Dispose();
        Closed?.Invoke(disconnect);
    }

    /// <summary>Works out why the channel closed: an exit, a detach or a crash.</summary>
    private async Task<Disconnect> ClassifyCloseAsync()
    {
        int? leaving = Volatile.Read(ref _leaving) is var l && l != NotLeaving ? l : null;
        if (_detachedHere && leaving is null) return new Disconnect.Detached();
        if (_process is not null)
        {
            // A detached child keeps running; give an exiting one time to finish.
            try
            {
                using var timeout = new CancellationTokenSource(leaving is null ? 300 : 5000);
                await _process.WaitForExitAsync(timeout.Token);
                return new Disconnect.Exited(_process.ExitCode);
            }
            catch (OperationCanceledException) { }
            catch (InvalidOperationException) { }
            return leaving is int code ? new Disconnect.Exited(code) : new Disconnect.Detached();
        }
        if (leaving is int left) return new Disconnect.Exited(left);
        if (_stream is ProcessStream relay)
        {
            // The relay checks inside the container whether the server still listens.
            return await relay.WaitForExitAsync(TimeSpan.FromSeconds(2)) == WslcRelay.ExitStillListening
                ? new Disconnect.Detached()
                : new Disconnect.Lost();
        }
        if (Info is not { IsLocal: true } info)
        {
            // On another machine: still taking connections means it was let go.
            if (Settings.Server is { } server && NvimAddress.Parse(server) is NvimAddress.Tcp tcp)
                return await StillListensAsync(tcp) ? new Disconnect.Detached() : new Disconnect.Lost();
            return new Disconnect.Lost();
        }
        // A crashed server can take a moment to go away.
        for (int i = 0; i < 6; i++)
        {
            if (!IsAlive(info.Pid)) return new Disconnect.Lost();
            await Task.Delay(50);
        }
        return new Disconnect.Detached();
    }

    /// <summary>
    /// Waits until <see cref="Address"/> answers from Windows. A forwarded
    /// port can show up on Windows a moment after nvim opens it, and nvim's
    /// <c>:connect</c> tries only once.
    /// True once it answers, false if not within <paramref name="limit"/>.
    /// </summary>
    public async Task<bool> WaitUntilReachableAsync(TimeSpan limit)
    {
        if (Address is not { } address || NvimAddress.Parse(address) is not NvimAddress.Tcp tcp) return true;
        var deadline = DateTime.UtcNow + limit;
        do
        {
            if (await AnswersAsync(tcp)) return true;
            await Task.Delay(50);
        }
        while (DateTime.UtcNow < deadline);
        return false;
    }

    /// <summary>True if the address still answers. Asked twice, 150ms apart, so a server on its way out isn't taken for alive.</summary>
    private static async Task<bool> StillListensAsync(NvimAddress.Tcp address)
    {
        if (!await AnswersAsync(address)) return false;
        await Task.Delay(150);
        return await AnswersAsync(address);
    }

    /// <summary>The request [0, 1, "nvim_get_mode", []] in msgpack: a call any nvim answers at once.</summary>
    private static readonly byte[] GetModeRequest = [0x94, 0x00, 0x01, 0xAD, .. "nvim_get_mode"u8, 0x90];

    /// <summary>
    /// True if nvim answers a request at the address. A connection alone
    /// proves nothing: a port forwarder can accept on Windows even after the
    /// server behind it has gone, then close the connection.
    /// </summary>
    internal static async Task<bool> AnswersAsync(NvimAddress.Tcp address)
    {
        try
        {
            using var timeout = new CancellationTokenSource(1000);
            using var probe = new System.Net.Sockets.TcpClient();
            await probe.ConnectAsync(address.Host, address.Port, timeout.Token);
            var stream = probe.GetStream();
            await stream.WriteAsync(GetModeRequest, timeout.Token);
            var reply = new byte[1];
            return await stream.ReadAsync(reply, timeout.Token) == 1;
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    public static bool IsAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        // Running as another user: it exists, we just can't look at it.
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    public static readonly string LocalHostname = SafeHostname();

    private static string SafeHostname()
    {
        try { return Dns.GetHostName(); } catch { return Environment.MachineName; }
    }

    // MARK: Requests the UI makes. None of them block, and before the connection is up they do nothing.

    private void Fire(string method, params MsgPackValue[] args) => _rpc?.Fire(method, args);

    /// <summary>The options map for nvim_ui_attach.</summary>
    internal static MsgPackValue AttachOptions(Options settings)
    {
        var options = new List<(string, MsgPackValue)> { ("ext_linegrid", true), ("rgb", true) };
        if (settings.ExtTabline) options.Add(("ext_tabline", true));
        if (settings.ExtPopupmenu) options.Add(("ext_popupmenu", true));
        if (settings.ExtCmdline || settings.ExtMessages) options.Add(("ext_cmdline", true));
        if (settings.ExtMessages) options.Add(("ext_messages", true));
        if (settings.ExtMultigrid) options.Add(("ext_multigrid", true));
        return MsgPackValue.Map([.. options]);
    }

    /// <summary>
    /// Selects a popup menu item with nvim_select_popupmenu_item, as &lt;C-n&gt; and &lt;C-p&gt; would.
    /// <paramref name="insert"/> puts the word in the text; <paramref name="finish"/> closes the menu.
    /// </summary>
    public void SelectPopupMenuItem(int item, bool insert, bool finish) =>
        Fire("nvim_select_popupmenu_item", item, insert, finish, MsgPackValue.EmptyMap);

    /// <summary>Tells nvim how many items the popup menu shows at once, for &lt;PageUp&gt; and &lt;PageDown&gt;.</summary>
    public void SetPopupMenuHeight(int height) => Fire("nvim_ui_pum_set_height", height);

    /// <summary>Tells nvim where the popup menu is, in grid cells, so its info float and mouse clicks line up with it.</summary>
    public void SetPopupMenuBounds(double width, double height, double row, double col) =>
        Fire("nvim_ui_pum_set_bounds", width, height, row, col);

    /// <summary>Sends keys with nvim_input.</summary>
    public void Input(string keys) => Fire("nvim_input", keys);

    /// <summary>
    /// Sends a mouse event with nvim_input_mouse. Without <c>ext_multigrid</c>
    /// the grid is 0 and nvim finds the window itself; with it, the cell is
    /// in the given grid's own coordinates.
    /// </summary>
    public void InputMouse(string button, string action, string modifiers, int row, int col, int grid = 0) =>
        Fire("nvim_input_mouse", button, action, modifiers, grid, row, col);

    public void TryResize(int columns, int rows) => Fire("nvim_ui_try_resize", columns, rows);

    /// <summary>Tells nvim whether this UI has focus. Gaining focus also makes it nvim's current UI.</summary>
    public void SetFocus(bool focused) => Fire("nvim_ui_set_focus", focused);

    public void Command(string command) => Fire("nvim_command", command);

    /// <summary>
    /// Runs a command that acts on "the current UI" (<c>:connect</c>,
    /// <c>:detach</c>). nvim's current UI is the one that attached or gained
    /// focus last, which may be another client, so claim it first. The
    /// command is typed with &lt;Cmd&gt;, so errors show in nvim like any
    /// typed command's. Through nvim_command, :connect failed with E5768 on
    /// the Mac once another client had used the server.
    /// </summary>
    public void CommandAsCurrentUi(string command)
    {
        SetFocus(true);
        Input("<Cmd>" + command.Replace("<", "<lt>") + "<CR>");
    }

    /// <summary>
    /// Opens files with :drop, which switches to a window already showing the
    /// file, or else edits it in the current window (split when that window
    /// has unsaved changes). The same Lua as the Mac app.
    /// </summary>
    public void Open(IReadOnlyList<string> paths)
    {
        if (Container is { } container)
        {
            // Windows paths (Explorer, drag and drop) aren't visible in the container.
            var unreachable = paths.Where(p => Wslc.ToContainerPath(p) is null).ToList();
            if (unreachable.Count > 0) Echo($"Not visible in container {container}: {string.Join(", ", unreachable)}");
            paths = paths.Select(Wslc.ToContainerPath).OfType<string>().ToList();
        }
        if (paths.Count == 0) return;
        Fire("nvim_exec_lua", LuaScripts.Open, MsgPackValue.Array(paths.Select(p => (MsgPackValue)p)));
    }

    /// <summary>The WSL container this server runs in, or null for one on Windows.</summary>
    public string? Container =>
        Settings.Container ?? (Settings.Server is { } s && NvimAddress.Parse(s) is NvimAddress.Wslc w ? w.Container : null);

    /// <summary>Shows a message in nvim and adds it to :messages.</summary>
    public void Echo(string message, string highlight = "WarningMsg") =>
        Fire("nvim_echo", MsgPackValue.Array(MsgPackValue.Array(message, highlight)), true, MsgPackValue.EmptyMap);

    /// <summary>
    /// Ends this connection without asking nvim: closes an embedded nvim's
    /// stdin (and kills it if it lingers), or closes the pipe or socket,
    /// which leaves a server running.
    /// </summary>
    public void Terminate()
    {
        _rpc?.Dispose();
        _stream?.Dispose();
        if (_process is null) return;
        try
        {
            if (!_process.HasExited && !_process.WaitForExit(1000)) _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
    }

    /// <summary>Lets go of a connection that is over, without stopping a server that may still run (after :detach).</summary>
    public void Release()
    {
        _rpc?.Dispose();
        _stream?.Dispose();
        _process?.Dispose();
    }

    public void Dispose()
    {
        Terminate();
        _process?.Dispose();
    }
}

/// <summary>How a command run on the server ended (<see cref="NvimClient.RunAsync"/>).</summary>
public sealed record CommandResult(int Code, string Stdout, string Stderr)
{
    public bool Succeeded => Code == 0;

    /// <summary>What to show when it failed: stderr, else stdout, else the exit code.</summary>
    public string Error => Stderr.Trim() is { Length: > 0 } e ? e : Stdout.Trim() is { Length: > 0 } o ? o : $"exit code {Code}";
}
