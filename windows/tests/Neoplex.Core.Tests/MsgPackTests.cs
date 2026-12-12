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
        var e = Assert.Throws<MsgPackDecodeException>(() => reader.Next());
        Assert.Equal(MsgPackDecodeError.Truncated, e.Error);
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

    [Fact]
    public void NvimHandles()
    {
        var handle = new NvimHandle(NvimHandleKind.Window, 1000);
        Assert.True(NvimHandle.TryFrom(MsgPackReader.Decode(MsgPackWriter.Encode(handle.ToMsgPack())), out var back));
        Assert.Equal(handle, back);
    }
}
