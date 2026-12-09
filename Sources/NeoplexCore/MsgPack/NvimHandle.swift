/// A Buffer, Window or Tabpage handle, sent by nvim as a msgpack ext type.
///
/// The ext type codes come from `nvim_get_api_info()` and have been stable
/// since the API was introduced. The payload is the handle id, itself
/// msgpack-encoded.
public enum NvimHandle: Sendable, Hashable, CustomStringConvertible {
    case buffer(Int64)
    case window(Int64)
    case tabpage(Int64)

    public static let bufferExtType: Int8 = 0
    public static let windowExtType: Int8 = 1
    public static let tabpageExtType: Int8 = 2

    public init?(extType: Int8, data: [UInt8]) {
        guard let id = (try? MsgPackDecoder.decode(data))?.int64Value else { return nil }
        switch extType {
        case Self.bufferExtType: self = .buffer(id)
        case Self.windowExtType: self = .window(id)
        case Self.tabpageExtType: self = .tabpage(id)
        default: return nil
        }
    }

    public init?(_ value: MsgPackValue) {
        guard case let .ext(type, data) = value else { return nil }
        self.init(extType: type, data: data)
    }

    public var id: Int64 {
        switch self {
        case let .buffer(id), let .window(id), let .tabpage(id): return id
        }
    }

    public var msgPackValue: MsgPackValue {
        let type: Int8
        switch self {
        case .buffer: type = Self.bufferExtType
        case .window: type = Self.windowExtType
        case .tabpage: type = Self.tabpageExtType
        }
        return .ext(type: type, data: MsgPackEncoder.encode(.int(id)))
    }

    public var description: String {
        switch self {
        case let .buffer(id): return "Buffer(\(id))"
        case let .window(id): return "Window(\(id))"
        case let .tabpage(id): return "Tabpage(\(id))"
        }
    }
}
