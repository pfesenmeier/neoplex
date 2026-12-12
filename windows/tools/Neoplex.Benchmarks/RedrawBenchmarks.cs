using BenchmarkDotNet.Attributes;
using Neoplex.Core.Model;
using Neoplex.Core.MsgPack;
using Neoplex.Core.Redraw;
using Neoplex.Core.Replay;
using Neoplex.Core.Rpc;

namespace Neoplex.Benchmarks;

/// <summary>
/// The redraw path, from nvim's bytes to the model, over one recording.
/// Each benchmark is one pass over the whole recording.
/// </summary>
[MemoryDiagnoser]
public class RedrawBenchmarks
{
    private List<Recording.Entry> _entries = [];
    private byte[] _fromNvim = [];
    private List<IReadOnlyList<MsgPackValue>> _redrawParams = [];
    private readonly RpcMessage _input = new RpcMessage.Request(42, "nvim_input", [MsgPackValue.String("<C-d>")]);
    private readonly MsgPackWriter _writer = new();

    [GlobalSetup]
    public void Setup()
    {
        _entries = Recording.Read(Paths.Recording);
        if (_entries.Any(e => e.Direction == Recording.Direction.Connection))
            throw new InvalidOperationException("the benchmark recording must hold a single connection");

        _fromNvim = _entries.Where(e => e.Direction == Recording.Direction.FromNvim).SelectMany(e => e.Bytes).ToArray();
        _redrawParams = Replayer.Messages(_entries)
            .Where(m => m.Direction == Recording.Direction.FromNvim)
            .Select(m => m.Rpc)
            .OfType<RpcMessage.Notification>()
            .Where(n => n.Method == "redraw")
            .Select(n => n.Params)
            .ToList();
    }

    [Benchmark]
    public int Decode() => DecodeInChunks(64 * 1024);

    [Benchmark]
    public int DecodeSmallChunks() => DecodeInChunks(4 * 1024);

    private int DecodeInChunks(int chunkSize)
    {
        var decoder = new MsgPackStreamDecoder();
        int count = 0;
        for (int i = 0; i < _fromNvim.Length; i += chunkSize)
        {
            decoder.Append(_fromNvim.AsSpan(i, Math.Min(chunkSize, _fromNvim.Length - i)));
            while (decoder.Next() is not null) count++;
        }
        return count;
    }

    [Benchmark]
    public int RedrawDecode()
    {
        int count = 0;
        foreach (var p in _redrawParams) count += RedrawEvent.Decode(p).Count;
        return count;
    }

    [Benchmark]
    public UiModel Replay() => Replayer.ReplayModel(_entries);

    /// <summary>As the app does: apply each batch, then take a snapshot for the UI thread.</summary>
    [Benchmark]
    public UiModel ReplayWithSnapshots()
    {
        var model = new UiModel();
        UiModel last = model;
        foreach (var batch in Replayer.RedrawBatches(_entries))
        {
            model.Apply(batch.Events);
            last = model.Snapshot();
        }
        return last;
    }

    [Benchmark]
    public byte[] Encode() => _input.Encode();

    /// <summary>As RpcConnection sends: into one writer that is reused.</summary>
    [Benchmark]
    public int EncodeReused()
    {
        _writer.Reset();
        _input.EncodeTo(_writer);
        return _writer.WrittenSpan.Length;
    }
}
