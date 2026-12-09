/// A msgpack-rpc message, as described in nvim's `:h rpc`.
public enum RPCMessage: Sendable, Equatable {
    case request(id: UInt32, method: String, params: [MsgPackValue])
    case response(id: UInt32, error: MsgPackValue, result: MsgPackValue)
    case notification(method: String, params: [MsgPackValue])

    private static let requestType: Int64 = 0
    private static let responseType: Int64 = 1
    private static let notificationType: Int64 = 2

    public init(_ value: MsgPackValue) throws {
        guard let items = value.arrayValue, let type = items.first?.int64Value else {
            throw RPCError.invalidMessage(value)
        }
        switch (type, items.count) {
        case (Self.requestType, 4):
            guard let id = items[1].int64Value.flatMap(UInt32.init(exactly:)),
                  let method = items[2].stringValue,
                  let params = items[3].arrayValue
            else { throw RPCError.invalidMessage(value) }
            self = .request(id: id, method: method, params: params)
        case (Self.responseType, 4):
            guard let id = items[1].int64Value.flatMap(UInt32.init(exactly:)) else {
                throw RPCError.invalidMessage(value)
            }
            self = .response(id: id, error: items[2], result: items[3])
        case (Self.notificationType, 3):
            guard let method = items[1].stringValue, let params = items[2].arrayValue else {
                throw RPCError.invalidMessage(value)
            }
            self = .notification(method: method, params: params)
        default:
            throw RPCError.invalidMessage(value)
        }
    }

    public var msgPackValue: MsgPackValue {
        switch self {
        case let .request(id, method, params):
            return .array([.int(Self.requestType), .uint(UInt64(id)), .string(method), .array(params)])
        case let .response(id, error, result):
            return .array([.int(Self.responseType), .uint(UInt64(id)), error, result])
        case let .notification(method, params):
            return .array([.int(Self.notificationType), .string(method), .array(params)])
        }
    }

    public var encoded: [UInt8] { MsgPackEncoder.encode(msgPackValue) }
}

public enum RPCError: Error, Sendable, CustomStringConvertible {
    /// nvim answered with an error object, usually `[type, message]`.
    case remote(MsgPackValue)
    /// The connection closed before a response arrived.
    case connectionClosed
    /// A value that is not a well-formed rpc message.
    case invalidMessage(MsgPackValue)
    /// The byte stream is not valid msgpack. The connection cannot recover.
    case corruptStream(MsgPackDecodeError)

    /// Builds the error object nvim uses itself: `[0, message]`.
    public static func errorObject(_ message: String) -> MsgPackValue {
        .array([.int(0), .string(message)])
    }

    public var description: String {
        switch self {
        case let .remote(error):
            return "nvim error: " + (error[1]?.stringValue ?? error.stringValue ?? error.description)
        case .connectionClosed: return "connection closed"
        case let .invalidMessage(value): return "invalid rpc message: \(value)"
        case let .corruptStream(error): return "corrupt msgpack stream: \(error)"
        }
    }
}
