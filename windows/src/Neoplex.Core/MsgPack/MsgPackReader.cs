using System.Buffers.Binary;
using System.Text;

namespace Neoplex.Core.MsgPack;

public enum MsgPackDecodeError
{
    /// <summary>The input ends in the middle of a value. More bytes may complete it.</summary>
    Truncated,
    /// <summary>A byte that is not a valid msgpack type marker (only 0xC1).</summary>
    InvalidMarker,
    /// <summary>Nesting is deeper than <see cref="MsgPackReader.MaxDepth"/>.</summary>
    TooDeep,
}

public sealed class MsgPackDecodeException(MsgPackDecodeError error, string? message = null)
    : Exception(message ?? error.ToString())
{
    public MsgPackDecodeError Error { get; } = error;
}

/// <summary>
/// Decodes one msgpack value at a time from a byte buffer.
/// </summary>
/// <remarks>
/// Lengths in the input are never trusted for allocation: a header that
/// claims more bytes than remain fails with Truncated before anything is
/// reserved.
/// </remarks>
public struct MsgPackReader
{
    /// <summary>nvim's messages nest about six levels deep; this keeps hostile input off the stack.</summary>
    public const int MaxDepth = 128;

    private readonly byte[] _bytes;
    private readonly int _end;
    public int Offset { get; private set; }

    public MsgPackReader(byte[] bytes, int offset = 0, int? end = null)
    {
        _bytes = bytes;
        Offset = offset;
        _end = end ?? bytes.Length;
    }

    public readonly bool IsAtEnd => Offset >= _end;

    /// <summary>Decodes a single value from a complete buffer.</summary>
    public static MsgPackValue Decode(byte[] bytes) => new MsgPackReader(bytes).Next();

    /// <summary>Decodes the next value. On error the offset is left where it was.</summary>
    public MsgPackValue Next()
    {
        int start = Offset;
        try
        {
            return ReadValue(0);
        }
        catch
        {
            Offset = start;
            throw;
        }
    }

    private MsgPackValue ReadValue(int depth)
    {
        if (depth >= MaxDepth) throw new MsgPackDecodeException(MsgPackDecodeError.TooDeep);
        byte marker = ReadByte();
        switch (marker)
        {
            case <= 0x7F: return MsgPackValue.UInt(marker);
            case <= 0x8F: return ReadMap(marker & 0x0F, depth);
            case <= 0x9F: return ReadArray(marker & 0x0F, depth);
            case <= 0xBF: return MsgPackValue.String(ReadString(marker & 0x1F));
            case 0xC0: return MsgPackValue.Nil;
            case 0xC1: throw new MsgPackDecodeException(MsgPackDecodeError.InvalidMarker, "invalid marker 0xC1");
            case 0xC2: return MsgPackValue.False;
            case 0xC3: return MsgPackValue.True;
            case 0xC4: return MsgPackValue.Binary(ReadBytes(ReadByte()));
            case 0xC5: return MsgPackValue.Binary(ReadBytes(ReadUInt16()));
            case 0xC6: return MsgPackValue.Binary(ReadBytes(ReadLength32()));
            case 0xC7: return ReadExt(ReadByte());
            case 0xC8: return ReadExt(ReadUInt16());
            case 0xC9: return ReadExt(ReadLength32());
            case 0xCA: return MsgPackValue.Float(BitConverter.Int32BitsToSingle((int)ReadUInt32()));
            case 0xCB: return MsgPackValue.Float(BitConverter.Int64BitsToDouble((long)ReadUInt64()));
            case 0xCC: return MsgPackValue.UInt(ReadByte());
            case 0xCD: return MsgPackValue.UInt(ReadUInt16());
            case 0xCE: return MsgPackValue.UInt(ReadUInt32());
            case 0xCF: return MsgPackValue.UInt(ReadUInt64());
            case 0xD0: return MsgPackValue.Int((sbyte)ReadByte());
            case 0xD1: return MsgPackValue.Int((short)ReadUInt16());
            case 0xD2: return MsgPackValue.Int((int)ReadUInt32());
            case 0xD3: return MsgPackValue.Int((long)ReadUInt64());
            case 0xD4: return ReadExt(1);
            case 0xD5: return ReadExt(2);
            case 0xD6: return ReadExt(4);
            case 0xD7: return ReadExt(8);
            case 0xD8: return ReadExt(16);
            case 0xD9: return MsgPackValue.String(ReadString(ReadByte()));
            case 0xDA: return MsgPackValue.String(ReadString(ReadUInt16()));
            case 0xDB: return MsgPackValue.String(ReadString(ReadLength32()));
            case 0xDC: return ReadArray(ReadUInt16(), depth);
            case 0xDD: return ReadArray(ReadLength32(), depth);
            case 0xDE: return ReadMap(ReadUInt16(), depth);
            case 0xDF: return ReadMap(ReadLength32(), depth);
            default: return MsgPackValue.Int((sbyte)marker); // negative fixint 0xE0...0xFF
        }
    }

    private MsgPackValue ReadArray(int count, int depth)
    {
        // Every element takes at least one byte, so this bound stops huge reservations.
        RequireAvailable(count);
        if (count == 0) return MsgPackValue.EmptyArray;
        var items = new MsgPackValue[count];
        for (int i = 0; i < count; i++) items[i] = ReadValue(depth + 1);
        return MsgPackValue.Array(items);
    }

    private MsgPackValue ReadMap(int count, int depth)
    {
        RequireAvailable((long)count * 2);
        if (count == 0) return MsgPackValue.EmptyMap;
        var pairs = new KeyValuePair<MsgPackValue, MsgPackValue>[count];
        for (int i = 0; i < count; i++)
        {
            var key = ReadValue(depth + 1);
            var value = ReadValue(depth + 1);
            pairs[i] = new(key, value);
        }
        return MsgPackValue.Map(pairs);
    }

    private string ReadString(int count)
    {
        RequireAvailable(count);
        var s = Encoding.UTF8.GetString(_bytes, Offset, count);
        Offset += count;
        return s;
    }

    private MsgPackValue ReadExt(int count)
    {
        var type = (sbyte)ReadByte();
        return MsgPackValue.Ext(type, ReadBytes(count));
    }

    private byte[] ReadBytes(int count)
    {
        RequireAvailable(count);
        var result = _bytes.AsSpan(Offset, count).ToArray();
        Offset += count;
        return result;
    }

    private byte ReadByte()
    {
        RequireAvailable(1);
        return _bytes[Offset++];
    }

    private ushort ReadUInt16()
    {
        RequireAvailable(2);
        var v = BinaryPrimitives.ReadUInt16BigEndian(_bytes.AsSpan(Offset));
        Offset += 2;
        return v;
    }

    private uint ReadUInt32()
    {
        RequireAvailable(4);
        var v = BinaryPrimitives.ReadUInt32BigEndian(_bytes.AsSpan(Offset));
        Offset += 4;
        return v;
    }

    /// <summary>A 32-bit length. Anything past int.MaxValue can never be satisfied by a byte[].</summary>
    private int ReadLength32()
    {
        uint v = ReadUInt32();
        if (v > int.MaxValue) throw new MsgPackDecodeException(MsgPackDecodeError.Truncated);
        return (int)v;
    }

    private ulong ReadUInt64()
    {
        RequireAvailable(8);
        var v = BinaryPrimitives.ReadUInt64BigEndian(_bytes.AsSpan(Offset));
        Offset += 8;
        return v;
    }

    private readonly void RequireAvailable(long count)
    {
        if (count < 0 || count > _end - Offset) throw new MsgPackDecodeException(MsgPackDecodeError.Truncated);
    }
}

/// <summary>Collects bytes as they arrive from a stream and hands out complete values.</summary>
public sealed class MsgPackStreamDecoder
{
    private byte[] _buffer = new byte[64 * 1024];
    private int _start;
    private int _end;

    /// <summary>Bytes received but not yet decoded into a value.</summary>
    public int PendingByteCount => _end - _start;

    public void Append(ReadOnlySpan<byte> bytes)
    {
        if (_end + bytes.Length > _buffer.Length)
        {
            int pending = _end - _start;
            if (pending + bytes.Length <= _buffer.Length && _start > 0)
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, pending);
            }
            else
            {
                var bigger = new byte[Math.Max(_buffer.Length * 2, pending + bytes.Length)];
                Buffer.BlockCopy(_buffer, _start, bigger, 0, pending);
                _buffer = bigger;
            }
            _start = 0;
            _end = pending;
        }
        bytes.CopyTo(_buffer.AsSpan(_end));
        _end += bytes.Length;
    }

    /// <summary>
    /// Returns the next complete value, or null if more bytes are needed.
    /// Throws for input that can never become valid.
    /// </summary>
    public MsgPackValue? Next()
    {
        if (_start == _end) return null;
        var reader = new MsgPackReader(_buffer, _start, _end);
        try
        {
            var value = reader.Next();
            _start = reader.Offset;
            if (_start == _end) _start = _end = 0;
            return value;
        }
        catch (MsgPackDecodeException e) when (e.Error == MsgPackDecodeError.Truncated)
        {
            return null;
        }
    }
}
