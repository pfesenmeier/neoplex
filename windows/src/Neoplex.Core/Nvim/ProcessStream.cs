using System.Diagnostics;
using System.Text;

namespace Neoplex.Core.Nvim;

/// <summary>
/// A child process's stdout and stdin as one duplex stream, for transports
/// that run a program (the wslc relay, later ssh). Disposing closes stdin,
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
