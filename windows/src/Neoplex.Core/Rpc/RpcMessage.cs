using Neoplex.Core.MsgPack;

namespace Neoplex.Core.Rpc;

/// <summary>A msgpack-rpc message, as described in nvim's <c>:h rpc</c>.</summary>
public abstract record RpcMessage
{
    public sealed record Request(uint Id, string Method, IReadOnlyList<MsgPackValue> Params) : RpcMessage;
    public sealed record Response(uint Id, MsgPackValue Error, MsgPackValue Result) : RpcMessage;
    public sealed record Notification(string Method, IReadOnlyList<MsgPackValue> Params) : RpcMessage;

    private const long RequestType = 0, ResponseType = 1, NotificationType = 2;

    public static RpcMessage Parse(MsgPackValue value)
    {
        if (value.ArrayValue is not { Count: > 0 } items || items[0].Int64Value is not long type)
            throw new RpcException.InvalidMessage(value);
        switch (type, items.Count)
        {
            case (RequestType, 4):
                if (ParseId(items[1]) is not uint rid || items[2].StringValue is not string method || items[3].ArrayValue is not { } p)
                    throw new RpcException.InvalidMessage(value);
                return new Request(rid, method, p);
            case (ResponseType, 4):
                if (ParseId(items[1]) is not uint id) throw new RpcException.InvalidMessage(value);
                return new Response(id, items[2], items[3]);
            case (NotificationType, 3):
                if (items[1].StringValue is not string name || items[2].ArrayValue is not { } np)
                    throw new RpcException.InvalidMessage(value);
                return new Notification(name, np);
            default:
                throw new RpcException.InvalidMessage(value);
        }
    }

    private static uint? ParseId(MsgPackValue v) => v.Int64Value is long l && l >= 0 && l <= uint.MaxValue ? (uint)l : null;

    public MsgPackValue ToMsgPack() => this switch
    {
        Request r => MsgPackValue.Array(MsgPackValue.Int(RequestType), MsgPackValue.UInt(r.Id), r.Method, MsgPackValue.Array(r.Params)),
        Response r => MsgPackValue.Array(MsgPackValue.Int(ResponseType), MsgPackValue.UInt(r.Id), r.Error, r.Result),
        Notification n => MsgPackValue.Array(MsgPackValue.Int(NotificationType), n.Method, MsgPackValue.Array(n.Params)),
        _ => throw new InvalidOperationException(),
    };

    public byte[] Encode() => MsgPackWriter.Encode(ToMsgPack());

    /// <summary>Appends the encoded message to a writer, without making a byte array.</summary>
    public void EncodeTo(MsgPackWriter writer) => writer.Write(ToMsgPack());
}

public abstract class RpcException(string message) : Exception(message)
{
    /// <summary>nvim answered with an error object, usually <c>[type, message]</c>.</summary>
    public sealed class Remote(MsgPackValue error)
        : RpcException("nvim error: " + (error[1]?.StringValue ?? error.StringValue ?? error.ToString()))
    {
        public MsgPackValue Error { get; } = error;
    }

    /// <summary>The connection closed before a response arrived.</summary>
    public sealed class ConnectionClosed() : RpcException("connection closed");

    /// <summary>A value that is not a well-formed rpc message.</summary>
    public sealed class InvalidMessage(MsgPackValue value) : RpcException($"invalid rpc message: {value}");

    /// <summary>The byte stream is not valid msgpack. The connection cannot recover.</summary>
    public sealed class CorruptStream(MsgPackDecodeException inner) : RpcException($"corrupt msgpack stream: {inner.Error}");

    /// <summary>Builds the error object nvim uses itself: <c>[0, message]</c>.</summary>
    public static MsgPackValue ErrorObject(string message) => MsgPackValue.Array(0, message);
}
