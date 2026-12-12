using Neoplex.Core.MsgPack;
using V = Neoplex.Core.MsgPack.MsgPackValue;

namespace Neoplex.Core.Tests;

public class MsgPackTests
{
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    [Theory]
    [InlineData(0L, "00")]
    [InlineData(127L, "7f")]
    [InlineData(128L, "cc80")]
    [InlineData(256L, "cd0100")]
    [InlineData(65536L, "ce00010000")]
    [InlineData(4294967296L, "cf0000000100000000")]
    [InlineData(-1L, "ff")]
    [InlineData(-32L, "e0")]
    [InlineData(-33L, "d0df")]
    [InlineData(-129L, "d1ff7f")]
    [InlineData(-32769L, "d2ffff7fff")]
    [InlineData(-2147483649L, "d3ffffffff7fffffff")]
    public void IntegersUseTheSmallestFormat(long value, string hex)
    {
        Assert.Equal(hex, Hex(MsgPackWriter.Encode(value)));
        Assert.Equal((V)value, MsgPackReader.Decode(Convert.FromHexString(hex)));
    }

    [Fact]
    public void RoundTripsEveryKind()
    {
        var value = V.Array(
            V.Nil, true, false, 1.5, "héllo", new string('x', 40), new string('y', 300),
            V.Binary([1, 2, 3]), V.Ext(1, [0x05]),
            V.Map(("a", 1), ("b", V.Array(1, 2, 3))),
            V.Array(Enumerable.Range(0, 20).Select(i => (V)i)));
        var decoded = MsgPackReader.Decode(MsgPackWriter.Encode(value));
        Assert.Equal(value, decoded);
    }

    [Fact]
    public void SignedAndUnsignedOfTheSameNumberAreEqual()
    {
        Assert.Equal(V.Int(5), V.UInt(5));
        Assert.NotEqual(V.Int(-1), V.UInt(ulong.MaxValue));
    }

    [Fact]
    public void Float32Decodes() =>
        Assert.Equal(1.5, MsgPackReader.Decode(Convert.FromHexString("ca3fc00000")).DoubleValue);

    [Fact]
    public void TruncatedInputThrowsAndLeavesTheOffset()
    {
        var reader = new MsgPackReader(Convert.FromHexString("92 01".Replace(" ", "")));
        // A ref struct can't go into the lambda Assert.Throws takes.
        MsgPackDecodeError? error = null;
        try { reader.Next(); }
        catch (MsgPackDecodeException e) { error = e.Error; }
        Assert.Equal(MsgPackDecodeError.Truncated, error);
        Assert.Equal(0, reader.Offset);
    }

    [Fact]
    public void HugeLengthsDoNotAllocate()
    {
        // An array header claiming 4 billion elements, with nothing after it.
        var e = Assert.Throws<MsgPackDecodeException>(() => MsgPackReader.Decode(Convert.FromHexString("ddffffffff")));
        Assert.Equal(MsgPackDecodeError.Truncated, e.Error);
    }

    [Fact]
    public void DeepNestingIsRejected()
    {
        var bytes = Enumerable.Repeat((byte)0x91, 200).Append((byte)0xC0).ToArray();
        var e = Assert.Throws<MsgPackDecodeException>(() => MsgPackReader.Decode(bytes));
        Assert.Equal(MsgPackDecodeError.TooDeep, e.Error);
    }

    [Fact]
    public void InvalidMarker()
    {
        var e = Assert.Throws<MsgPackDecodeException>(() => MsgPackReader.Decode([0xC1]));
        Assert.Equal(MsgPackDecodeError.InvalidMarker, e.Error);
    }

    [Fact]
    public void StreamDecoderHandsOutValuesAsTheyComplete()
    {
        var bytes = MsgPackWriter.Encode(V.Array("one", 2)).Concat(MsgPackWriter.Encode("three")).ToArray();
        var decoder = new MsgPackStreamDecoder();
        var values = new List<V>();
        foreach (var b in bytes)
        {
            decoder.Append([b]);
            while (decoder.Next() is { } v) values.Add(v);
        }
        Assert.Equal([V.Array("one", 2), "three"], values);
        Assert.Equal(0, decoder.PendingByteCount);
    }

    private static V EveryKind() => V.Array(
        V.Nil, true, false, 1.5, (V)(float)1.5, "héllo", new string('x', 40), new string('y', 300), new string('z', 70000),
        V.Binary([1, 2, 3]), V.Binary(new byte[300]), V.Binary(new byte[70000]),
        V.Ext(1, [0x05]), V.Ext(1, [1, 2]), V.Ext(1, [1, 2, 3, 4]), V.Ext(1, new byte[8]), V.Ext(1, new byte[16]),
        V.Ext(2, [1, 2, 3]), V.Ext(2, new byte[300]), V.Ext(2, new byte[70000]),
        -1, -100, -1000, -100000, -10000000000, 200, 1000, 100000, 10000000000, V.UInt(ulong.MaxValue),
        V.Map(("a", 1), ("b", V.Array(1, 2, 3))),
        V.Map(Enumerable.Range(0, 20).Select(i => ($"k{i}", (V)i)).ToArray()),
        V.Map(Enumerable.Range(0, 70000).Select(i => new KeyValuePair<V, V>(i, i)).ToArray()),
        V.Array(Enumerable.Range(0, 20).Select(i => (V)i)),
        V.Array(Enumerable.Range(0, 70000).Select(i => (V)i)));

    [Fact]
    public void TrySkipAgreesWithNextOnLength()
    {
        foreach (var item in EveryKind().ArrayValue!.Append(EveryKind()))
        {
            var bytes = MsgPackWriter.Encode(item);
            var reader = new MsgPackReader(bytes);
            reader.Next();
            Assert.True(MsgPackReader.TrySkip(bytes, out int length), item.ToString());
            Assert.Equal(reader.Offset, length);
            // Every proper prefix is incomplete.
            for (int cut = 0; cut < Math.Min(bytes.Length, 64); cut++)
                Assert.False(MsgPackReader.TrySkip(bytes.AsSpan(0, cut), out _));
            Assert.False(MsgPackReader.TrySkip(bytes.AsSpan(0, bytes.Length - 1), out _));
        }
    }

    [Fact]
    public void TrySkipThrowsLikeNext()
    {
        Assert.Equal(MsgPackDecodeError.InvalidMarker,
            Assert.Throws<MsgPackDecodeException>(() => MsgPackReader.TrySkip([0x92, 0x01, 0xC1], out _)).Error);
        var deep = Enumerable.Repeat((byte)0x91, 200).Append((byte)0xC0).ToArray();
        Assert.Equal(MsgPackDecodeError.TooDeep,
            Assert.Throws<MsgPackDecodeException>(() => MsgPackReader.TrySkip(deep, out _)).Error);
    }

    [Fact]
    public void StreamDecoderGivesTheSameValuesByteByByteAsAtOnce()
    {
        // Big enough that the decoder's buffer grows and moves mid-value.
        var bytes = MsgPackWriter.Encode(EveryKind()).Concat(MsgPackWriter.Encode(V.Array("x", 1))).ToArray();

        var whole = new MsgPackStreamDecoder();
        whole.Append(bytes);
        var expected = new List<V>();
        while (whole.Next() is { } v) expected.Add(v);

        var trickle = new MsgPackStreamDecoder();
        var actual = new List<V>();
        foreach (var b in bytes)
        {
            trickle.Append([b]);
            while (trickle.Next() is { } v) actual.Add(v);
        }
        Assert.Equal(2, expected.Count);
        Assert.Equal(expected, actual);
        Assert.Equal(0, trickle.PendingByteCount);
    }

    [Fact]
    public void TrySkipOnAHugeTruncatedHeaderAllocatesNothing()
    {
        byte[] header = [0xdd, 0xff, 0xff, 0xff, 0xff];
        MsgPackReader.TrySkip(header, out _); // warm up
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.False(MsgPackReader.TrySkip(header, out _));
        Assert.False(MsgPackReader.TrySkip([0xdb, 0xff, 0xff, 0xff, 0xff], out _));
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }

    [Fact]
    public void CachedValuesDecodeAndCompareLikeFreshOnes()
    {
        // A grid_line cell ["a", 12], an empty cell, a negative fixint, a non-printable
        // one-byte string and numbers just outside the cached range.
        V[] values = [V.Array("a", 12), V.Array("", 0), -32, -33, 255, 256, V.UInt(255), V.UInt(256), "\u007f", "~", " "];
        foreach (var value in values)
        {
            var bytes = MsgPackWriter.Encode(value);
            var first = MsgPackReader.Decode(bytes);
            var second = MsgPackReader.Decode(bytes);
            Assert.Equal(value, first);
            Assert.Equal(first, second);
            Assert.Equal(value.ToString(), first.ToString());
        }
        Assert.Equal(MsgPackKind.Int, V.Int(5).Kind);
        Assert.Equal(MsgPackKind.UInt, V.UInt(5).Kind);
        Assert.Equal("a", MsgPackReader.Decode([0xA1, (byte)'a']).StringValue);
    }

    [Fact]
    public void AReusedWriterWritesTheSameBytesAsAFreshOne()
    {
        // Strings whose UTF-8 length is right at the fixstr and str8 limits, with
        // multi-byte characters so the byte count differs from the char count.
        V[] values =
        [
            new string('é', 15) + "x", new string('é', 16), new string('€', 85), new string('€', 86),
            "", "héllo", V.Array("nvim_input", V.Array("<C-d>")), V.Map(("ключ", "值")),
        ];
        var writer = new MsgPackWriter();
        writer.Write(new string('z', 5000)); // leave a larger message behind in the buffer
        foreach (var value in values)
        {
            writer.Reset();
            writer.Write(value);
            Assert.Equal(Hex(MsgPackWriter.Encode(value)), Hex(writer.WrittenSpan.ToArray()));
            Assert.Equal(value, MsgPackReader.Decode(writer.ToArray()));
        }
    }

    [Fact]
    public void NvimHandles()
    {
        var handle = new NvimHandle(NvimHandleKind.Window, 1000);
        Assert.True(NvimHandle.TryFrom(MsgPackReader.Decode(MsgPackWriter.Encode(handle.ToMsgPack())), out var back));
        Assert.Equal(handle, back);
    }
}
