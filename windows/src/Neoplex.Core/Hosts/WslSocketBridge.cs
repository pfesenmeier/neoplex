using System.Diagnostics;
using System.Text;

namespace Neoplex.Core.Nvim;

/// <summary>
/// WSL → Windows (docs/design/hosts.md, Bridges): Unix sockets in one distro
/// that lead to nvim servers on Windows, so nvim in the distro can
/// <c>:connect</c> to them. One process per distro, Lua/bridge.lua run by the
/// distro's own nvim, carries every socket; adding or removing one is a line
/// on its stdin. Each connection runs nvim.exe with Lua/relay.lua through WSL
/// interop, so nothing is installed on either side.
/// </summary>
public sealed class WslSocketBridge : IDisposable
{
    /// <summary>The folder bridge sockets go in, under the distro's runtime dir.</summary>
    public const string Folder = "/neoplex/win/";

    public string Distro { get; }

    private readonly Lock _gate = new();
    private Process? _process;
    /// <summary>Where the sockets are, once the bridge has said.</summary>
    private string? _directory;
    /// <summary>Pipe names that should have a socket.</summary>
    private readonly HashSet<string> _wanted = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Pipe names the bridge said are listening.</summary>
    private readonly HashSet<string> _listening = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <summary>Why the bridge isn't running, when it failed to start.</summary>
    public string? Problem { get; private set; }

    public WslSocketBridge(string distro)
    {
        Distro = distro;
        _ = StartAsync();
    }

    /// <summary>
    /// The Windows pipe a bridge socket leads to: <c>…/neoplex/win/nvim.4242.0</c>
    /// is <c>//./pipe/nvim.4242.0</c>. Null for any other path.
    /// </summary>
    public static string? PipeOf(string socketPath)
    {
        int at = socketPath.LastIndexOf(Folder, StringComparison.Ordinal);
        if (at < 0) return null;
        var name = socketPath[(at + Folder.Length)..];
        return name.Length > 0 && !name.Contains('/') ? "//./pipe/" + name : null;
    }

    /// <summary>The bridge name for a Windows pipe address: its pipe name, when it is a plain local one.</summary>
    public static string? NameFor(string pipeAddress) =>
        NvimAddress.Parse(pipeAddress) is NvimAddress.NamedPipe { Server: "." } pipe
            && pipe.PipeName.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
            ? pipe.PipeName : null;

    /// <summary>The socket path for a pipe in this distro, once it is listening; else null.</summary>
    public string? SocketFor(string pipeAddress)
    {
        if (NameFor(pipeAddress) is not { } name) return null;
        lock (_gate) return _directory is { } dir && _listening.Contains(name) ? $"{dir}/{name}" : null;
    }

    /// <summary>Makes the sockets exactly those for <paramref name="pipeAddresses"/>.</summary>
    public void Set(IEnumerable<string> pipeAddresses)
    {
        var names = pipeAddresses.Select(NameFor).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            foreach (var gone in _wanted.Except(names).ToList())
            {
                _wanted.Remove(gone);
                _listening.Remove(gone);
                Send($"remove {gone}");
            }
            foreach (var added in names.Except(_wanted).ToList())
            {
                _wanted.Add(added);
                Send($"add {added}");
            }
        }
    }

    /// <summary>Adds one socket without touching the others.</summary>
    public void Add(string pipeAddress)
    {
        if (NameFor(pipeAddress) is not { } name) return;
        lock (_gate)
        {
            if (_wanted.Add(name)) Send($"add {name}");
        }
    }

    /// <summary>Under the lock. Lines sent before the bridge is up are sent when it is.</summary>
    private void Send(string line)
    {
        if (_process is not { HasExited: false } p || _directory is null) return;
        try
        {
            p.StandardInput.Write(line + "\n");
            p.StandardInput.Flush();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException) { }
    }

    private async Task StartAsync()
    {
        try
        {
            var nvimExe = NvimLocator.Find() ?? throw new HostException("no nvim.exe on Windows to relay with");
            var exeInDistro = WslExe.ToLinuxPath(nvimExe, Distro) ?? throw new HostException($"{Distro} can't see {nvimExe}");
            var login = await WslExe.LoginAsync(Distro);
            var bridge = Convert.ToBase64String(Encoding.UTF8.GetBytes(LuaScripts.Bridge));
            var relay = Convert.ToBase64String(Encoding.UTF8.GetBytes(LuaScripts.Relay));
            var start = WslExe.NvimStartInfo(Distro, login,
            [
                "--clean", "--headless", "--cmd",
                $"lua loadstring(vim.base64.decode('{bridge}'), 'bridge.lua')"
                    + $"(vim.base64.decode('{Convert.ToBase64String(Encoding.UTF8.GetBytes(exeInDistro))}'), '{relay}')",
            ]);
            var process = new Process { StartInfo = start, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => { if (e.Data is { } line) OnLine(line.TrimEnd('\r')); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 } line) Problem = line; };
            process.Exited += (_, _) =>
            {
                lock (_gate)
                {
                    _listening.Clear();
                    _directory = null;
                }
            };
            lock (_gate)
            {
                if (_disposed) return;
                process.Start();
                _process = process;
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception e) when (e is HostException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Problem = e.Message;
        }
    }

    private void OnLine(string line)
    {
        lock (_gate)
        {
            if (line.StartsWith("dir ", StringComparison.Ordinal))
            {
                _directory = line[4..];
                foreach (var name in _wanted) Send($"add {name}");
            }
            else if (line.StartsWith("ok ", StringComparison.Ordinal))
            {
                var name = line[3..];
                if (_wanted.Contains(name)) _listening.Add(name);
            }
            else if (line.StartsWith("err ", StringComparison.Ordinal))
            {
                Problem = line[4..];
            }
        }
    }

    /// <summary>Closes the bridge's stdin: it removes its sockets and exits.</summary>
    public void Dispose()
    {
        Process? process;
        lock (_gate)
        {
            _disposed = true;
            process = _process;
            _process = null;
        }
        if (process is null) return;
        try
        {
            process.StandardInput.Close();
            if (!process.WaitForExit(2000)) process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException) { }
        process.Dispose();
    }
}
