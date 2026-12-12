using System.Diagnostics;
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

/// <summary>
/// One <c>nvim --embed</c> child over stdio, turned into typed redraw
/// batches. The first slice of the Mac app's NvimClient: no sockets,
/// :restart or :connect yet (W4b).
/// </summary>
/// <remarks>
/// Events arrive in order on the rpc reader thread, which is the "model
/// thread" of docs/architecture.md: apply a batch to the model there and
/// hand the renderer a snapshot.
/// </remarks>
public sealed class NvimClient : IDisposable
{
    public sealed class Options
    {
        public required string Executable { get; init; }
        public IReadOnlyList<string> Files { get; init; } = [];
        public string? WorkingDirectory { get; init; }
        public int Columns { get; init; } = 80;
        public int Rows { get; init; } = 24;
        /// <summary>Extra arguments for nvim, before the file list (tests use --clean).</summary>
        public IReadOnlyList<string> ExtraArguments { get; init; } = [];
        /// <summary>Attach to an nvim older than <see cref="NvimVersion.Minimum"/> anyway, for development.</summary>
        public bool AllowOlderNvim { get; init; }
        /// <summary>Records every byte, in the Mac app's format.</summary>
        public string? RecordPath { get; init; }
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
    }

    public sealed class StartException(string message, Exception? inner = null) : Exception(message, inner);

    public Options Settings { get; }
    /// <summary>The rpc channel. Available once StartAsync has spawned nvim.</summary>
    public RpcConnection Rpc => _rpc ?? throw new InvalidOperationException("not started");
    public NvimVersion? Version { get; private set; }
    public long? ChannelId { get; private set; }

    /// <summary>One complete redraw batch, ending with flush. Raised on the reader thread.</summary>
    public event Action<List<RedrawEvent>>? Redraw;
    /// <summary>Any notification other than redraw. Raised on the reader thread.</summary>
    public event Action<string, IReadOnlyList<MsgPackValue>>? OtherNotification;
    /// <summary>A line nvim wrote to stderr.</summary>
    public event Action<string>? Stderr;
    /// <summary>The connection ended; the exit code if nvim exited. Always the last event.</summary>
    public event Action<int?>? Closed;

    private readonly Process _process;
    private readonly RecordingWriter? _recorder;
    private readonly RedrawBatcher _batcher = new();

    public NvimClient(Options options)
    {
        Settings = options;
        _recorder = options.RecordPath is { } path ? new RecordingWriter(path) : null;

        var psi = new ProcessStartInfo(options.Executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = options.WorkingDirectory ?? Environment.CurrentDirectory,
        };
        psi.ArgumentList.Add("--embed");
        foreach (var a in options.ExtraArguments) psi.ArgumentList.Add(a);
        if (options.Files.Count > 0)
        {
            psi.ArgumentList.Add("--");
            foreach (var f in options.Files) psi.ArgumentList.Add(f);
        }
        if (options.PathPrefix.Count > 0)
            psi.Environment["PATH"] = string.Join(Path.PathSeparator, [.. options.PathPrefix, Environment.GetEnvironmentVariable("PATH") ?? ""]);
        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.ErrorDataReceived += (_, e) => { if (e.Data is { } line) Stderr?.Invoke(line); };
    }

    private RpcConnection? _rpc;

    /// <summary>
    /// Answers requests from nvim (the clipboard provider's) on the reader
    /// thread. Set it before <see cref="StartAsync"/>.
    /// </summary>
    public Func<string, IReadOnlyList<MsgPackValue>, MsgPackValue>? RequestHandler { get; set; }

    /// <summary>Spawns nvim, checks its version and attaches as a UI.</summary>
    public async Task<NvimVersion> StartAsync()
    {
        try
        {
            _process.Start();
        }
        catch (Exception e)
        {
            throw new StartException($"could not start {Settings.Executable}: {e.Message}", e);
        }
        _process.BeginErrorReadLine();

        _rpc = new RpcConnection(_process.StandardOutput.BaseStream, _process.StandardInput.BaseStream, _recorder);
        _rpc.Notification += OnNotification;
        _rpc.RequestHandler = RequestHandler;
        _rpc.Closed += _ => OnClosed();
        _rpc.Start();

        try
        {
            var apiInfo = await _rpc.RequestAsync("nvim_get_api_info");
            if (NvimVersion.FromApiInfo(apiInfo) is not NvimVersion version)
                throw new StartException("could not read the nvim version from nvim_get_api_info");
            Version = version;
            ChannelId = apiInfo[0]?.Int64Value;
            if (version.CompareTo(NvimVersion.Minimum) < 0 && !Settings.AllowOlderNvim)
                throw new StartException($"nvim {version} is too old; Neoplex needs {NvimVersion.Minimum} or newer");

            await _rpc.RequestAsync("nvim_set_client_info",
                "neoplex",
                MsgPackValue.Map(("major", 0), ("minor", 1), ("patch", 0)),
                "ui",
                MsgPackValue.EmptyMap,
                MsgPackValue.Map(("platform", "windows")));
            // Before nvim_ui_attach, which is before an embedded nvim reads the
            // user's config, so a config that sets g:clipboard wins.
            if (Settings.InstallClipboard)
                await _rpc.RequestAsync("nvim_exec_lua", LuaScripts.Clipboard,
                    MsgPackValue.Array(ClipboardProvider.SetMethod, ClipboardProvider.GetMethod));
            await _rpc.RequestAsync("nvim_ui_attach",
                Settings.Columns, Settings.Rows,
                MsgPackValue.Map(("ext_linegrid", true), ("rgb", true)));
            return version;
        }
        catch (RpcException.ConnectionClosed)
        {
            int? code = _process.WaitForExit(2000) ? _process.ExitCode : null;
            throw new StartException("nvim exited during startup" + (code is int c ? $" (exit code {c})" : ""));
        }
        catch (RpcException e)
        {
            throw new StartException($"nvim did not start: {e.Message}", e);
        }
    }

    private void OnNotification(string method, IReadOnlyList<MsgPackValue> args)
    {
        if (method != "redraw")
        {
            OtherNotification?.Invoke(method, args);
            return;
        }
        foreach (var batch in _batcher.Add(RedrawEvent.Decode(args))) Redraw?.Invoke(batch);
    }

    private void OnClosed()
    {
        int? code = null;
        try { if (_process.WaitForExit(2000)) code = _process.ExitCode; } catch (InvalidOperationException) { }
        _recorder?.Dispose();
        Closed?.Invoke(code);
    }

    // MARK: Requests the UI makes. None of them block.

    /// <summary>Sends keys with nvim_input.</summary>
    public void Input(string keys) => Rpc.Fire("nvim_input", keys);

    /// <summary>Sends a mouse event with nvim_input_mouse, on grid 0 so nvim finds the window itself.</summary>
    public void InputMouse(string button, string action, string modifiers, int row, int col) =>
        Rpc.Fire("nvim_input_mouse", button, action, modifiers, 0, row, col);

    public void TryResize(int columns, int rows) => Rpc.Fire("nvim_ui_try_resize", columns, rows);

    public void SetFocus(bool focused) => Rpc.Fire("nvim_ui_set_focus", focused);

    public void Command(string command) => Rpc.Fire("nvim_command", command);

    /// <summary>
    /// Opens files with :drop, which switches to a window already showing the
    /// file, or else edits it in the current window (split when that window
    /// has unsaved changes). The same Lua as the Mac app.
    /// </summary>
    public void Open(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        Rpc.Fire("nvim_exec_lua", LuaScripts.Open, MsgPackValue.Array(paths.Select(p => (MsgPackValue)p)));
    }

    /// <summary>Closes nvim's stdin, which ends an embedded nvim; kills it if it lingers.</summary>
    public void Terminate()
    {
        _rpc?.Dispose();
        try
        {
            if (!_process.HasExited && !_process.WaitForExit(1000)) _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
    }

    public void Dispose()
    {
        Terminate();
        _process.Dispose();
    }
}
