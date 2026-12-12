using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Neoplex.Core.MsgPack;

/// <summary>Encodes values into msgpack bytes, always picking the smallest format.</summary>
public sealed class MsgPackWriter
{
    private readonly ArrayBufferWriter<byte> _out = new();

    public ReadOnlySpan<byte> WrittenSpan => _out.WrittenSpan;
    public int Capacity => _out.Capacity;
    public byte[] ToArray() => _out.WrittenSpan.ToArray();

    /// <summary>Empties the writer but keeps its buffer, so it can be reused for the next message.</summary>
    public void Reset() => _out.ResetWrittenCount();

    public static byte[] Encode(MsgPackValue value)
    {
        var w = new MsgPackWriter();
        w.Write(value);
        return w.ToArray();
    }

    public void Write(MsgPackValue value)
    {
        switch (value.Kind)
        {
            case MsgPackKind.Nil: Byte(0xC0); break;
            case MsgPackKind.Bool: Byte(value.BoolValue!.Value ? (byte)0xC3 : (byte)0xC2); break;
            case MsgPackKind.Int: WriteInt(value.Int64Value!.Value); break;
            case MsgPackKind.UInt: WriteUInt(value.UInt64Value!.Value); break;
            case MsgPackKind.Float:
                Byte(0xCB);
                BinaryPrimitives.WriteInt64BigEndian(_out.GetSpan(8), BitConverter.DoubleToInt64Bits(value.DoubleValue!.Value));
                _out.Advance(8);
                break;
            case MsgPackKind.String:
                var str = value.StringValue!;
                int n = Encoding.UTF8.GetByteCount(str);
                if (n < 32) Byte((byte)(0xA0 | n));
                else LengthHeader(n, 0xD9, 0xDA, 0xDB);
                _out.Advance(Encoding.UTF8.GetBytes(str, _out.GetSpan(n)));
                break;
            case MsgPackKind.Binary:
                var bin = value.BinaryValue!;
                LengthHeader(bin.Length, 0xC4, 0xC5, 0xC6);
                Bytes(bin);
                break;
            case MsgPackKind.Array:
                var items = value.ArrayValue!;
                if (items.Count < 16) Byte((byte)(0x90 | items.Count));
                else LengthHeader(items.Count, null, 0xDC, 0xDD);
                foreach (var item in items) Write(item);
                break;
            case MsgPackKind.Map:
                var pairs = value.MapValue!;
                if (pairs.Count < 16) Byte((byte)(0x80 | pairs.Count));
                else LengthHeader(pairs.Count, null, 0xDE, 0xDF);
                foreach (var (k, v) in pairs)
                {
                    Write(k);
                    Write(v);
                }
                break;
            case MsgPackKind.Ext:
                var data = value.BinaryValue!;
                switch (data.Length)
                {
                    case 1: Byte(0xD4); break;
                    case 2: Byte(0xD5); break;
                    case 4: Byte(0xD6); break;
                    case 8: Byte(0xD7); break;
                    case 16: Byte(0xD8); break;
                    default: LengthHeader(data.Length, 0xC7, 0xC8, 0xC9); break;
                }
                Byte((byte)value.ExtType);
                Bytes(data);
                break;
        }
    }

    private void WriteInt(long i)
    {
        if (i >= 0) { WriteUInt((ulong)i); return; }
        if (i >= -32) Byte((byte)(sbyte)i);
        else if (i >= sbyte.MinValue) { Byte(0xD0); Byte((byte)(sbyte)i); }
        else if (i >= short.MinValue) { Byte(0xD1); Big16((ushort)(short)i); }
        else if (i >= int.MinValue) { Byte(0xD2); Big32((uint)(int)i); }
        else { Byte(0xD3); Big64((ulong)i); }
    }

    private void WriteUInt(ulong u)
    {
        if (u < 0x80) Byte((byte)u);
        else if (u <= 0xFF) { Byte(0xCC); Byte((byte)u); }
        else if (u <= 0xFFFF) { Byte(0xCD); Big16((ushort)u); }
        else if (u <= 0xFFFF_FFFF) { Byte(0xCE); Big32((uint)u); }
        else { Byte(0xCF); Big64(u); }
    }

    /// <summary>Writes an 8, 16 or 32 bit length with the given marker bytes.</summary>
    private void LengthHeader(int count, byte? small, byte medium, byte large)
    {
        if (small is byte s && count <= 0xFF) { Byte(s); Byte((byte)count); }
        else if (count <= 0xFFFF) { Byte(medium); Big16((ushort)count); }
        else { Byte(large); Big32((uint)count); }
    }

    private void Byte(byte b)
    {
        _out.GetSpan(1)[0] = b;
        _out.Advance(1);
    }

    private void Bytes(ReadOnlySpan<byte> b) => _out.Write(b);

    private void Big16(ushort v) { BinaryPrimitives.WriteUInt16BigEndian(_out.GetSpan(2), v); _out.Advance(2); }
    private void Big32(uint v) { BinaryPrimitives.WriteUInt32BigEndian(_out.GetSpan(4), v); _out.Advance(4); }
    private void Big64(ulong v) { BinaryPrimitives.WriteUInt64BigEndian(_out.GetSpan(8), v); _out.Advance(8); }
}
