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

    /// <summary>
    /// Finds the length of the first value in <paramref name="bytes"/> by walking headers only.
    /// Allocates nothing. Returns false when the input ends before the value does.
    /// </summary>
    /// <remarks>
    /// Same limits as <see cref="Next"/>: throws for InvalidMarker and TooDeep, and
    /// treats a length that claims more bytes than remain as truncated.
    /// </remarks>
    public static bool TrySkip(ReadOnlySpan<byte> bytes, out int length)
    {
        Span<long> left = stackalloc long[SkipStackSize];
        var state = SkipState.Start(left);
        bool complete = Skip(bytes, ref state, left);
        length = complete ? state.Offset : 0;
        return complete;
    }

    /// <summary>Size of the stack <see cref="Skip"/> needs: one count per nesting level.</summary>
    internal const int SkipStackSize = MaxDepth + 1;

    /// <summary>Where a skip stopped: always at a value boundary, so it can resume when more bytes arrive.</summary>
    internal struct SkipState
    {
        /// <summary>Bytes skipped so far, from the start of the value.</summary>
        public int Offset;
        /// <summary>Nesting level of the next value. left[Depth] values remain at that level.</summary>
        public int Depth;

        public static SkipState Start(Span<long> left)
        {
            left[0] = 1;
            return default;
        }
    }

    /// <summary>
    /// Skips the rest of one value, resuming from <paramref name="state"/>. On false the
    /// state is left at the last value boundary reached, ready to resume once more
    /// bytes are appended to <paramref name="b"/>.
    /// </summary>
    internal static bool Skip(ReadOnlySpan<byte> b, ref SkipState state, Span<long> left)
    {
        // Plain locals with no try/finally and no ref uses, so the JIT keeps them in registers.
        // The current level's count lives in `remaining`; left[] holds only the levels above.
        int o = state.Offset;
        int depth = state.Depth;
        long remaining = left[depth];
        while (true)
        {
            while (remaining == 0)
            {
                if (depth == 0) goto Done;
                remaining = left[--depth];
            }
            // Same order as ReadValue: depth first, then bytes.
            if (depth >= MaxDepth) throw new MsgPackDecodeException(MsgPackDecodeError.TooDeep);
            if (o >= b.Length) goto Done;

            int p = o;
            byte marker = b[p++];

            // Fast paths for what redraw is mostly made of: small ints, short strings, small arrays.
            if (marker <= 0x7F || marker >= 0xE0)
            {
                o = p;
                remaining--;
                continue;
            }
            if (marker is >= 0xA0 and <= 0xBF)
            {
                int len = marker & 0x1F;
                if (len > b.Length - p) goto Done;
                o = p + len;
                remaining--;
                continue;
            }

            long payload = 0;   // bytes to skip after the header
            long children = 0;  // values one level down; a map pair counts as two
            int lengthSize = 0; // size of a length field that follows the marker
            switch (marker)
            {
                case <= 0x8F: children = (marker & 0x0F) * 2L; break;
                case <= 0x9F: children = marker & 0x0F; break;
                case 0xC0 or 0xC2 or 0xC3: break;
                case 0xC1: throw new MsgPackDecodeException(MsgPackDecodeError.InvalidMarker, "invalid marker 0xC1");
                case 0xC4 or 0xC7 or 0xD9: lengthSize = 1; break;
                case 0xC5 or 0xC8 or 0xDA or 0xDC or 0xDE: lengthSize = 2; break;
                case 0xC6 or 0xC9 or 0xDB or 0xDD or 0xDF: lengthSize = 4; break;
                case 0xCC or 0xD0: payload = 1; break;
                case 0xCD or 0xD1: payload = 2; break;
                case 0xCA or 0xCE or 0xD2: payload = 4; break;
                case 0xCB or 0xCF or 0xD3: payload = 8; break;
                // Fixext: a type byte, then the data.
                case 0xD4: payload = 2; break;
                case 0xD5: payload = 3; break;
                case 0xD6: payload = 5; break;
                case 0xD7: payload = 9; break;
                case 0xD8: payload = 17; break;
            }
            if (lengthSize != 0)
            {
                if (lengthSize > b.Length - p) goto Done;
                long length = lengthSize switch
                {
                    1 => b[p],
                    2 => BinaryPrimitives.ReadUInt16BigEndian(b[p..]),
                    _ => BinaryPrimitives.ReadUInt32BigEndian(b[p..]),
                };
                p += lengthSize;
                switch (marker)
                {
                    case 0xC7 or 0xC8 or 0xC9: payload = length + 1; break; // ext: type byte, then data
                    case 0xDC or 0xDD: children = length; break;
                    case 0xDE or 0xDF: children = length * 2; break;
                    default: payload = length; break; // bin, str
                }
            }
            // Every child takes at least one byte: the same bound ReadArray and ReadMap use.
            if (payload > b.Length - p || children > b.Length - p) goto Done;

            o = p + (int)payload;
            remaining--;
            if (children > 0)
            {
                left[depth++] = remaining;
                remaining = children;
            }
        }

    Done:
        left[depth] = remaining;
        state.Offset = o;
        state.Depth = depth;
        return depth == 0 && remaining == 0;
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
            case <= 0xBF: return ReadFixString(marker & 0x1F);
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

    /// <summary>A fixstr. Empty and one-character ASCII strings come from a shared table.</summary>
    private MsgPackValue ReadFixString(int count)
    {
        if (count == 0) return MsgPackValue.EmptyString;
        if (count == 1)
        {
            RequireAvailable(1);
            byte c = _bytes[Offset];
            if (c is >= 0x20 and <= 0x7E)
            {
                Offset++;
                return MsgPackValue.AsciiChar(c);
            }
        }
        return MsgPackValue.String(ReadString(count));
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

    // Progress of the skip over the value at _start. Offsets are relative to _start,
    // so they stay valid when Append moves the pending bytes.
    private readonly long[] _skipLeft = new long[MsgPackReader.SkipStackSize];
    private MsgPackReader.SkipState _skip;
    private bool _skipping;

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
        // Build the value only once all of it is here, so a partial message is
        // never decoded and thrown away. The skip resumes where the last call
        // stopped, so a big message is walked once however many reads it spans.
        if (!_skipping)
        {
            _skip = MsgPackReader.SkipState.Start(_skipLeft);
            _skipping = true;
        }
        if (!MsgPackReader.Skip(_buffer.AsSpan(_start, _end - _start), ref _skip, _skipLeft)) return null;
        _skipping = false;
        int length = _skip.Offset;
        var value = new MsgPackReader(_buffer, _start, _start + length).Next();
        _start += length;
        if (_start == _end) _start = _end = 0;
        return value;
    }
}
