using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Neoplex.Core.MsgPack;
using Neoplex.Core.Model;
using Neoplex.Core.Redraw;
using Neoplex.Core.Rpc;

namespace Neoplex.Core.Replay;

/// <summary>
/// The raw bytes of one nvim session, for replaying bugs as tests. The same
/// file format as the Mac app, so a recording from either is a test on both.
/// </summary>
/// <remarks>
/// <code>
/// magic    "NPLXREC" + version byte (2; version 1 files still read)
/// entries  direction: u8    0 = from nvim, 1 = to nvim,
///                           2 = a new connection starts here (bytes: the server address)
///          timestamp: u64   nanoseconds since the recording started (big-endian)
///          length:    u32   (big-endian)
///          bytes
/// </code>
/// </remarks>
public static class Recording
{
    public static readonly byte[] Magic = [.. "NPLXREC"u8, 2];
    private static readonly byte[] ReadableVersions = [1, 2];

    public enum Direction : byte { FromNvim = 0, ToNvim = 1, Connection = 2 }

    public sealed record Entry(Direction Direction, ulong Timestamp, byte[] Bytes);

    public sealed class ReadException(string message) : Exception(message);

    public static byte[] Encode(Entry entry)
    {
        var out_ = new byte[13 + entry.Bytes.Length];
        out_[0] = (byte)entry.Direction;
        BinaryPrimitives.WriteUInt64BigEndian(out_.AsSpan(1), entry.Timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(out_.AsSpan(9), (uint)entry.Bytes.Length);
        entry.Bytes.CopyTo(out_, 13);
        return out_;
    }

    /// <summary>
    /// Parses a whole recording. A cut-off final entry (the app was killed while
    /// writing) is dropped rather than failing the whole file. An unknown
    /// direction byte is corruption, not a cut-off, and always throws.
    /// </summary>
    public static List<Entry> Decode(byte[] data, bool allowTruncatedTail = true)
    {
        if (data.Length < Magic.Length || !data.AsSpan(0, Magic.Length - 1).SequenceEqual(Magic.AsSpan(0, Magic.Length - 1))
            || Array.IndexOf(ReadableVersions, data[Magic.Length - 1]) < 0)
            throw new ReadException("not a neoplex recording (bad magic)");
        var entries = new List<Entry>();
        int i = Magic.Length;
        while (i < data.Length)
        {
            byte dir = data[i++];
            if (dir > 2) throw new ReadException($"entry {entries.Count} has unknown direction byte {dir}; the recording is corrupt");
            if (data.Length - i < 12)
            {
                if (allowTruncatedTail) break;
                throw new ReadException($"recording ends in the middle of entry {entries.Count}");
            }
            ulong timestamp = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(i));
            uint length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(i + 8));
            i += 12;
            if ((ulong)(data.Length - i) < length)
            {
                if (allowTruncatedTail) break;
                throw new ReadException($"recording ends in the middle of entry {entries.Count}");
            }
            entries.Add(new Entry((Direction)dir, timestamp, data.AsSpan(i, (int)length).ToArray()));
            i += (int)length;
        }
        return entries;
    }

    /// <summary>Reads a recording, also one the app is still writing (its cut-off tail is dropped).</summary>
    public static List<Entry> Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var bytes = new MemoryStream();
        file.CopyTo(bytes);
        return Decode(bytes.ToArray());
    }
}

/// <summary>Appends entries to a recording file. Safe to call from any thread.</summary>
public sealed class RecordingWriter : IDisposable
{
    private readonly FileStream _file;
    private readonly object _lock = new();
    private readonly long _start = Stopwatch.GetTimestamp();

    public RecordingWriter(string path)
    {
        _file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        _file.Write(Recording.Magic);
    }

    public void Record(Recording.Direction direction, byte[] bytes)
    {
        var ns = (ulong)(Stopwatch.GetElapsedTime(_start).Ticks * 100);
        var encoded = Recording.Encode(new Recording.Entry(direction, ns, bytes));
        lock (_lock)
        {
            try { _file.Write(encoded); _file.Flush(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Marks the start of a new connection, so replay starts a new stream.</summary>
    public void MarkConnection(string address) => Record(Recording.Direction.Connection, Encoding.UTF8.GetBytes(address));

    public void Dispose()
    {
        lock (_lock) _file.Dispose();
    }
}

/// <summary>Turns a recording back into rpc messages and redraw batches.</summary>
public static class Replayer
{
    /// <param name="Connection">How many connection entries come before this message (0 before the first).</param>
    public sealed record Message(Recording.Direction Direction, ulong Timestamp, RpcMessage Rpc, int Connection);

    /// <param name="Timestamp">The time of the flush.</param>
    /// <param name="Connection">As in Message. A batch from a new connection starts from an empty model.</param>
    public sealed record Batch(ulong Timestamp, List<RedrawEvent> Events, int Connection);

    /// <summary>Decodes every rpc message in the recording, in order.</summary>
    public static List<Message> Messages(IEnumerable<Recording.Entry> entries)
    {
        var decoders = NewDecoders();
        var result = new List<Message>();
        int connection = 0;
        foreach (var entry in entries)
        {
            if (entry.Direction == Recording.Direction.Connection)
            {
                connection++;
                decoders = NewDecoders();
                continue;
            }
            var decoder = decoders[entry.Direction];
            decoder.Append(entry.Bytes);
            while (true)
            {
                MsgPackValue? value;
                try { value = decoder.Next(); }
                catch (MsgPackDecodeException e) { throw new RpcException.CorruptStream(e); }
                if (value is null) break;
                result.Add(new Message(entry.Direction, entry.Timestamp, RpcMessage.Parse(value), connection));
            }
        }
        return result;
    }

    private static Dictionary<Recording.Direction, MsgPackStreamDecoder> NewDecoders() => new()
    {
        [Recording.Direction.FromNvim] = new(),
        [Recording.Direction.ToNvim] = new(),
    };

    /// <summary>
    /// The redraw batches nvim sent, each ending with flush. Events after the
    /// last flush of each connection are dropped.
    /// </summary>
    public static List<Batch> RedrawBatches(IEnumerable<Recording.Entry> entries)
    {
        var batcher = new RedrawBatcher();
        var result = new List<Batch>();
        int connection = 0;
        foreach (var m in Messages(entries))
        {
            if (m.Direction != Recording.Direction.FromNvim) continue;
            if (m.Connection != connection)
            {
                connection = m.Connection;
                batcher = new RedrawBatcher();
            }
            if (m.Rpc is not RpcMessage.Notification { Method: "redraw" } n) continue;
            foreach (var batch in batcher.Add(RedrawEvent.Decode(n.Params)))
                result.Add(new Batch(m.Timestamp, batch, connection));
        }
        return result;
    }

    /// <summary>The model after every flush in a recording; a reattach starts from an empty model.</summary>
    public static UiModel ReplayModel(IEnumerable<Recording.Entry> entries)
    {
        var model = new UiModel();
        int connection = 0;
        foreach (var batch in RedrawBatches(entries))
        {
            if (batch.Connection != connection)
            {
                connection = batch.Connection;
                model = new UiModel();
            }
            model.Apply(batch.Events);
        }
        return model;
    }
}
