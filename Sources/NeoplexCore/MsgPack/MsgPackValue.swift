/// One msgpack value.
///
/// Maps keep their pairs in wire order, because msgpack allows any key type
/// and nvim's redraw maps are small enough that a linear lookup is fine.
public enum MsgPackValue: Sendable, Equatable {
    case `nil`
    case bool(Bool)
    case int(Int64)
    case uint(UInt64)
    case float(Double)
    case string(String)
    case binary([UInt8])
    case array([MsgPackValue])
    case map([(MsgPackValue, MsgPackValue)])
    case ext(type: Int8, data: [UInt8])

    public static func == (lhs: MsgPackValue, rhs: MsgPackValue) -> Bool {
        switch (lhs, rhs) {
        case (.nil, .nil): return true
        case let (.bool(a), .bool(b)): return a == b
        case let (.int(a), .int(b)): return a == b
        case let (.uint(a), .uint(b)): return a == b
        // Signed and unsigned encodings of the same number count as equal.
        case let (.int(a), .uint(b)), let (.uint(b), .int(a)): return a >= 0 && UInt64(a) == b
        case let (.float(a), .float(b)): return a == b || (a.isNaN && b.isNaN)
        case let (.string(a), .string(b)): return a == b
        case let (.binary(a), .binary(b)): return a == b
        case let (.array(a), .array(b)): return a == b
        case let (.map(a), .map(b)):
            return a.count == b.count && zip(a, b).allSatisfy { $0.0 == $1.0 && $0.1 == $1.1 }
        case let (.ext(t1, d1), .ext(t2, d2)): return t1 == t2 && d1 == d2
        default: return false
        }
    }
}

// MARK: - Accessors

extension MsgPackValue {
    public var isNil: Bool { if case .nil = self { return true } else { return false } }

    public var boolValue: Bool? { if case let .bool(b) = self { return b } else { return nil } }

    /// Any integer that fits in Int. nvim sends small positive numbers as uint.
    public var intValue: Int? {
        switch self {
        case let .int(i): return Int(exactly: i)
        case let .uint(u): return Int(exactly: u)
        default: return nil
        }
    }

    public var int64Value: Int64? {
        switch self {
        case let .int(i): return i
        case let .uint(u): return Int64(exactly: u)
        default: return nil
        }
    }

    public var doubleValue: Double? {
        switch self {
        case let .float(d): return d
        case let .int(i): return Double(i)
        case let .uint(u): return Double(u)
        default: return nil
        }
    }

    /// Strings, and binary data read as UTF-8 (nvim sometimes sends bin for text).
    public var stringValue: String? {
        switch self {
        case let .string(s): return s
        case let .binary(b): return String(decoding: b, as: UTF8.self)
        default: return nil
        }
    }

    public var arrayValue: [MsgPackValue]? { if case let .array(a) = self { return a } else { return nil } }

    public var mapValue: [(MsgPackValue, MsgPackValue)]? { if case let .map(m) = self { return m } else { return nil } }

    /// Look up a string key in a map. Returns nil for non-maps and missing keys.
    public subscript(key: String) -> MsgPackValue? {
        guard case let .map(pairs) = self else { return nil }
        for (k, v) in pairs where k.stringValue == key { return v }
        return nil
    }

    /// Array element, or nil when out of range or not an array.
    public subscript(index: Int) -> MsgPackValue? {
        guard case let .array(items) = self, items.indices.contains(index) else { return nil }
        return items[index]
    }
}

// MARK: - Literals

extension MsgPackValue: ExpressibleByNilLiteral, ExpressibleByBooleanLiteral, ExpressibleByIntegerLiteral,
    ExpressibleByFloatLiteral, ExpressibleByStringLiteral, ExpressibleByArrayLiteral,
    ExpressibleByDictionaryLiteral
{
    public init(nilLiteral: ()) { self = .nil }
    public init(booleanLiteral value: Bool) { self = .bool(value) }
    public init(integerLiteral value: Int64) { self = .int(value) }
    public init(floatLiteral value: Double) { self = .float(value) }
    public init(stringLiteral value: String) { self = .string(value) }
    public init(arrayLiteral elements: MsgPackValue...) { self = .array(elements) }
    public init(dictionaryLiteral elements: (MsgPackValue, MsgPackValue)...) { self = .map(elements) }
}

extension MsgPackValue: CustomStringConvertible {
    public var description: String {
        switch self {
        case .nil: return "nil"
        case let .bool(b): return String(b)
        case let .int(i): return String(i)
        case let .uint(u): return String(u)
        case let .float(d): return String(d)
        case let .string(s): return String(reflecting: s)
        case let .binary(b): return "bin(\(b.count) bytes)"
        case let .array(a): return "[" + a.map(\.description).joined(separator: ", ") + "]"
        case let .map(m): return "{" + m.map { "\($0.0): \($0.1)" }.joined(separator: ", ") + "}"
        case let .ext(t, d):
            if let handle = NvimHandle(extType: t, data: d) { return handle.description }
            return "ext(\(t), \(d.count) bytes)"
        }
    }
}
