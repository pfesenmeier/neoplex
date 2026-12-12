namespace Neoplex.Core.MsgPack;

public enum NvimHandleKind : sbyte { Buffer = 0, Window = 1, Tabpage = 2 }

/// <summary>
/// A Buffer, Window or Tabpage handle, sent by nvim as a msgpack ext type.
/// The payload is the handle id, itself msgpack-encoded.
/// </summary>
public readonly record struct NvimHandle(NvimHandleKind Kind, long Id)
{
    public static bool TryFrom(MsgPackValue value, out NvimHandle handle)
    {
        handle = default;
        if (value.Kind != MsgPackKind.Ext || value.ExtType is < 0 or > 2) return false;
        try
        {
            if (MsgPackReader.Decode(value.BinaryValue!).Int64Value is not long id) return false;
            handle = new NvimHandle((NvimHandleKind)value.ExtType, id);
            return true;
        }
        catch (MsgPackDecodeException)
        {
            return false;
        }
    }

    public MsgPackValue ToMsgPack() => MsgPackValue.Ext((sbyte)Kind, MsgPackWriter.Encode(MsgPackValue.Int(Id)));

    public override string ToString() => $"{Kind}({Id})";
}
