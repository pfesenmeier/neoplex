using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Neoplex.Core.Nvim;

/// <summary>
/// Runs things in a WSL distro through <c>wsl.exe</c> (docs/windows.md, WSL in detail).
/// </summary>
public static class Wsl
{
    public sealed class WslException(string message, Exception? inner = null) : Exception(message, inner);

    /// <summary>The wsl.exe in System32. Null when WSL is not installed.</summary>
    public static string? Executable { get; } =
        Path.Combine(Environment.SystemDirectory, "wsl.exe") is var path && File.Exists(path) ? path : null;

    /// <summary>
    /// How long to wait for wsl.exe to answer: a stopped distro boots the VM
    /// first, which can take a few seconds.
    /// </summary>
    public static TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>The installed distros, from <c>wsl.exe --list --quiet</c>. Empty when WSL is not installed.</summary>
    public static async Task<List<string>> ListDistrosAsync(CancellationToken cancel = default)
    {
        if (Executable is null) return [];
        var start = NewStartInfo();
        start.ArgumentList.Add("--list");
        start.ArgumentList.Add("--quiet");
        // wsl.exe writes its own output as UTF-16LE whatever the console code page is.
        start.StandardOutputEncoding = Encoding.Unicode;
        var (code, output, _) = await RunAsync(start, StartTimeout, cancel);
        if (code != 0) return [];
        return ParseDistroList(output);
    }

    /// <summary>Reads <c>wsl --list --quiet</c> output: one name per line, maybe with a BOM or NULs.</summary>
    public static List<string> ParseDistroList(string output) =>
        output.Replace("\0", "").Trim('﻿').Split('\n')
            .Select(line => line.Trim().Trim('﻿'))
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

    /// <summary>
    /// The login shell's view of <paramref name="distro"/>, asked once per
    /// distro: wsl.exe alone runs programs with a plain environment whose PATH
    /// has no <c>~/.local/bin</c>, mise shims and so on (docs/windows.md, WSL in detail).
    /// </summary>
    public static Task<Login> LoginAsync(string distro)
    {
        var task = Logins.GetOrAdd(distro, d => LoginUncachedAsync(d));
        // A failure (the distro is still installing, nvim not there yet) is asked again next time.
        task.ContinueWith(t => Logins.TryRemove(new(distro, task)), TaskContinuationOptions.NotOnRanToCompletion);
        return task;
    }

    /// <summary>The absolute path of nvim in <paramref name="distro"/>, as the user's login shell finds it.</summary>
    public static async Task<string> FindNvimAsync(string distro) => (await LoginAsync(distro)).Nvim;

    private const string BaseMarker = "__NEOPLEX_BASE__", Marker = "__NEOPLEX_NVIM__", EnvMarker = "__NEOPLEX_ENV__";

    /// <summary>Variables that belong to one shell or one wsl.exe session, never passed on.</summary>
    private static readonly HashSet<string> Volatile = ["PWD", "OLDPWD", "SHLVL", "_", "WSL_INTEROP", "PS1", "PS2", "PROMPT_COMMAND"];

    private static async Task<Login> LoginUncachedAsync(string distro)
    {
        var start = DistroStartInfo(distro);
        // Print the environment wsl.exe gives a program, then run the login shell
        // for nvim's path and its own environment.
        // -i as well as -l: mise, nvm and similar tools often add to PATH only in the rc file.
        // The markers skip anything the profile prints first. The login shell's script is
        // passed as $1, so it needs no quoting, and it uses nothing fish lacks.
        start.ArgumentList.Add("sh");
        start.ArgumentList.Add("-c");
        // wsl.exe --exec may not set SHELL; the passwd entry has it then.
        start.ArgumentList.Add(
            $"printf '%s\\0' {BaseMarker}; env -0; "
            + "shell=\"${SHELL:-$(getent passwd \"$(id -un)\" | cut -d: -f7)}\"; "
            + "exec \"${shell:-/bin/sh}\" -l -i -c \"$1\"");
        start.ArgumentList.Add("sh");
        start.ArgumentList.Add($"printf '%s\\n' {Marker}; command -v nvim; printf '%s\\n' {EnvMarker}; env -0");
        var (code, output, error) = await RunAsync(start, StartTimeout, default);
        return ParseLogin(output)
            ?? throw new WslException(code == 0 || output.Contains(Marker)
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
        return rest.Split('\n')
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith('/'));
    }

    /// <summary>
    /// A wsl.exe start info that runs nvim with <paramref name="arguments"/>
    /// in a distro with the login environment, in <paramref name="directory"/>
    /// (a Linux path, a Windows path wsl.exe translates, or null for home).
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
    /// <c>\\wsl$\…</c>) is <c>/home/me</c> in Ubuntu. Null for a path the
    /// distro can't reach: another distro's share, or another network share.
    /// </summary>
    public static string? ToLinuxPath(string windowsPath, string distro)
    {
        var p = windowsPath.Replace('\\', '/');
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
        // Already a Linux path, or relative: leave it alone.
        return p.StartsWith('/') || !Path.IsPathRooted(windowsPath) ? p : null;
    }

    /// <summary>A wsl.exe start info that runs a program directly (<c>--exec</c>, no shell) in a distro.</summary>
    public static ProcessStartInfo DistroStartInfo(string distro, string? directory = null)
    {
        var start = NewStartInfo();
        start.ArgumentList.Add("--distribution");
        start.ArgumentList.Add(distro);
        // Home by default, not the Windows directory under /mnt/c.
        start.ArgumentList.Add("--cd");
        start.ArgumentList.Add(directory ?? "~");
        start.ArgumentList.Add("--exec");
        return start;
    }

    private static ProcessStartInfo NewStartInfo() =>
        new(Executable ?? throw new WslException("WSL is not installed"))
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
        using var process = Process.Start(start) ?? throw new WslException("could not start wsl.exe");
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
            throw new WslException($"wsl.exe did not answer within {timeout.TotalSeconds:0}s");
        }
        return (process.ExitCode, await output, await error);
    }

    internal static string FirstLine(string text) =>
        text.Replace("\0", "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "no output";
}

/// <summary>
/// Reaches a server inside a distro through the Lua relay
/// (Sources/NeoplexCore/Lua/relay.lua) run by the distro's own nvim over
/// wsl.exe's stdio. Nothing is installed in the distro: the script is passed
/// on the command line.
/// </summary>
public static class WslRelay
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
    public static async Task<ProcessStream> ConnectAsync(NvimAddress.Wsl address, TimeSpan retry, CancellationToken cancel = default)
    {
        if (address.Path.Length == 0)
            throw new NvimTransport.ConnectException($"{address}: no socket path after the distro");
        string nvim;
        try
        {
            nvim = await Wsl.FindNvimAsync(address.Distro);
        }
        catch (Wsl.WslException e)
        {
            throw new NvimTransport.ConnectException($"{address}: {e.Message}", e);
        }

        var start = Wsl.DistroStartInfo(address.Distro);
        start.ArgumentList.Add(nvim);
        foreach (var a in Arguments(address.Path, retry)) start.ArgumentList.Add(a);
        var stream = ProcessStream.Start(start);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(retry + Wsl.StartTimeout);
            var first = new byte[1];
            int n;
            try
            {
                n = await stream.ReadAsync(first, limit.Token);
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new NvimTransport.ConnectException($"{address}: the relay did not connect within {(retry + Wsl.StartTimeout).TotalSeconds:0}s");
            }
            if (n == 1 && first[0] == (byte)'K') return stream;
            var code = await stream.WaitForExitAsync(TimeSpan.FromSeconds(2));
            var reason = Wsl.FirstLine(stream.ErrorText);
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

/// <summary>
/// A child process's stdout and stdin as one duplex stream, for transports
/// that run a program (the WSL relay, later ssh). Disposing closes stdin,
/// which ends the relay, and kills the process if it doesn't exit.
/// </summary>
public sealed class ProcessStream : Stream
{
    private readonly Process _process;
    private Stream _read = null!;
    private Stream _write = null!;
    private readonly StringBuilder _error = new();
    private int _disposed;

    private ProcessStream(Process process) => _process = process;

    public static ProcessStream Start(ProcessStartInfo start)
    {
        start.UseShellExecute = false;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.CreateNoWindow = true;
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        var stream = new ProcessStream(process);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (stream._error) stream._error.AppendLine(e.Data);
        };
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            process.Dispose();
            throw new NvimTransport.ConnectException($"could not start {start.FileName}: {e.Message}", e);
        }
        stream._read = process.StandardOutput.BaseStream;
        stream._write = process.StandardInput.BaseStream;
        process.BeginErrorReadLine();
        return stream;
    }

    /// <summary>What the process wrote to stderr so far.</summary>
    public string ErrorText
    {
        get { lock (_error) return _error.ToString(); }
    }

    /// <summary>The exit code, waiting up to <paramref name="timeout"/>; null if it is still running.</summary>
    public async Task<int?> WaitForExitAsync(TimeSpan timeout)
    {
        try
        {
            using var limit = new CancellationTokenSource(timeout);
            await _process.WaitForExitAsync(limit.Token);
            return _process.ExitCode;
        }
        catch (OperationCanceledException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => _read.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => _read.Read(buffer);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default) => _read.ReadAsync(buffer, cancel);
    public override void Write(byte[] buffer, int offset, int count) => _write.Write(buffer, offset, count);
    public override void Write(ReadOnlySpan<byte> buffer) => _write.Write(buffer);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancel = default) => _write.WriteAsync(buffer, cancel);
    public override void Flush() => _write.Flush();
    public override Task FlushAsync(CancellationToken cancel) => _write.FlushAsync(cancel);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _write.Dispose(); } catch (IOException) { }
            try
            {
                // Closing stdin ends the relay; don't leave one behind if it hangs.
                if (!_process.WaitForExit(1000)) _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            _read.Dispose();
            _process.Dispose();
        }
        base.Dispose(disposing);
    }
}
