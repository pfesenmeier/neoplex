using System.Collections.Concurrent;
using Neoplex.Core.MsgPack;
using Neoplex.Core.Replay;

namespace Neoplex.Core.Rpc;

/// <summary>
/// msgpack-rpc in both directions over a pair of streams (stdio pipes now;
/// named pipes and sockets later, W4b).
/// </summary>
/// <remarks>
/// Notifications and requests from nvim are delivered in order on the
/// reader thread, which plays the part of the Mac app's model queue.
/// </remarks>
public sealed class RpcConnection : IDisposable
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly RecordingWriter? _recorder;
    private readonly Lock _writeLock = new();

    /// <summary>Reused for every outgoing message. Only touched under the write lock.</summary>
    private MsgPackWriter _writer = new();

    /// <summary>A writer that grew past this for one large message is replaced, so it doesn't keep the memory.</summary>
    private const int MaxKeptWriterCapacity = 1024 * 1024;
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<MsgPackValue>> _pending = new();
    private int _nextId;
    private int _closed;

    /// <summary>A notification from nvim. Runs on the reader thread.</summary>
    public event Action<string, IReadOnlyList<MsgPackValue>>? Notification;

    /// <summary>
    /// Answers a request from nvim on the reader thread. Throw an
    /// <see cref="RpcException"/> to answer with an error. Without a handler,
    /// every request gets an error.
    /// </summary>
    public Func<string, IReadOnlyList<MsgPackValue>, MsgPackValue>? RequestHandler { get; set; }

    /// <summary>The connection ended: end of stream, a write failure or corrupt input. Raised once.</summary>
    public event Action<Exception?>? Closed;

    public RpcConnection(Stream input, Stream output, RecordingWriter? recorder = null)
    {
        _input = input;
        _output = output;
        _recorder = recorder;
    }

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>Starts the reader thread.</summary>
    public void Start()
    {
        var thread = new Thread(ReadLoop) { IsBackground = true, Name = "neoplex rpc reader" };
        thread.Start();
    }

    public Task<MsgPackValue> RequestAsync(string method, params MsgPackValue[] args)
    {
        var id = unchecked((uint)Interlocked.Increment(ref _nextId));
        var tcs = new TaskCompletionSource<MsgPackValue>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        if (IsClosed)
        {
            _pending.TryRemove(id, out _);
            tcs.TrySetException(new RpcException.ConnectionClosed());
            return tcs.Task;
        }
        Send(new RpcMessage.Request(id, method, args));
        return tcs.Task;
    }

    /// <summary>Sends a request and ignores the answer, apart from logging an error.</summary>
    public void Fire(string method, params MsgPackValue[] args)
    {
        RequestAsync(method, args).ContinueWith(
            t => System.Diagnostics.Debug.WriteLine($"{method} failed: {t.Exception?.InnerException?.Message}"),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    public void Notify(string method, params MsgPackValue[] args) => Send(new RpcMessage.Notification(method, args));

    private void Send(RpcMessage message)
    {
        var value = message.ToMsgPack();
        try
        {
            lock (_writeLock)
            {
                _writer.Reset();
                _writer.Write(value);
                var bytes = _writer.WrittenSpan;
                _recorder?.Record(Recording.Direction.ToNvim, bytes);
                _output.Write(bytes);
                _output.Flush();
                if (_writer.Capacity > MaxKeptWriterCapacity) _writer = new MsgPackWriter();
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            Close(e);
        }
    }

    private void ReadLoop()
    {
        var decoder = new MsgPackStreamDecoder();
        var buffer = new byte[64 * 1024];
        Exception? error = null;
        try
        {
            while (true)
            {
                int n = _input.Read(buffer, 0, buffer.Length);
                if (n <= 0) break;
                var chunk = buffer.AsSpan(0, n);
                _recorder?.Record(Recording.Direction.FromNvim, chunk);
                decoder.Append(chunk);
                while (true)
                {
                    MsgPackValue? value;
                    try { value = decoder.Next(); }
                    catch (MsgPackDecodeException e) { throw new RpcException.CorruptStream(e); }
                    if (value is null) break;
                    Dispatch(RpcMessage.Parse(value));
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or RpcException)
        {
            error = e;
        }
        Close(error);
    }

    private void Dispatch(RpcMessage message)
    {
        switch (message)
        {
            case RpcMessage.Response r:
                if (_pending.TryRemove(r.Id, out var tcs))
                {
                    if (r.Error.IsNil) tcs.TrySetResult(r.Result);
                    else tcs.TrySetException(new RpcException.Remote(r.Error));
                }
                break;
            case RpcMessage.Notification n:
                Notification?.Invoke(n.Method, n.Params);
                break;
            case RpcMessage.Request q:
                MsgPackValue result = MsgPackValue.Nil, err = MsgPackValue.Nil;
                try
                {
                    if (RequestHandler is { } handler) result = handler(q.Method, q.Params);
                    else err = RpcException.ErrorObject($"neoplex does not handle {q.Method}");
                }
                catch (RpcException.Remote e) { err = e.Error; }
                catch (Exception e) { err = RpcException.ErrorObject(e.Message); }
                Send(new RpcMessage.Response(q.Id, err, result));
                break;
        }
    }

    private void Close(Exception? error)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        foreach (var id in _pending.Keys)
            if (_pending.TryRemove(id, out var tcs)) tcs.TrySetException(new RpcException.ConnectionClosed());
        Closed?.Invoke(error);
    }

    /// <summary>
    /// Ends the connection now, without waiting for the reader thread: a
    /// read on an anonymous pipe doesn't wake when the pipe is closed under
    /// it. The reader stops by itself once the other end goes away.
    /// </summary>
    public void Abandon()
    {
        Close(null);
        Dispose();
    }

    public void Dispose()
    {
        try { _output.Dispose(); } catch { }
        try { _input.Dispose(); } catch { }
    }
}
