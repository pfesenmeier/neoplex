public enum MsgPackDecodeError: Error, Equatable {
    /// The input ends in the middle of a value. More bytes may complete it.
    case truncated
    /// A byte that is not a valid msgpack type marker (only 0xC1).
    case invalidMarker(UInt8)
    /// Nesting is deeper than `MsgPackDecoder.maxDepth`.
    case tooDeep
}

/// Decodes one msgpack value at a time from a byte buffer.
///
/// Lengths in the input are never trusted for allocation: a header that
/// claims more bytes than remain fails with `.truncated` before anything
/// is reserved.
public struct MsgPackDecoder {
    /// nvim's messages nest about six levels deep. The limit keeps hostile
    /// input from overflowing the stack of a background thread (512 KB).
    public static let maxDepth = 128

    private let bytes: [UInt8]
    public private(set) var offset: Int

    public init(bytes: [UInt8], offset: Int = 0) {
        self.bytes = bytes
        self.offset = offset
    }

    public var isAtEnd: Bool { offset >= bytes.count }

    /// Decodes a single value from a complete buffer.
    public static func decode(_ bytes: [UInt8]) throws -> MsgPackValue {
        var decoder = MsgPackDecoder(bytes: bytes)
        return try decoder.next()
    }

    /// Decodes the next value. On error the offset is left where it was.
    public mutating func next() throws -> MsgPackValue {
        let start = offset
        do {
            return try readValue(depth: 0)
        } catch {
            offset = start
            throw error
        }
    }

    private mutating func readValue(depth: Int) throws -> MsgPackValue {
        guard depth < Self.maxDepth else { throw MsgPackDecodeError.tooDeep }
        let marker = try readByte()
        switch marker {
        case 0x00 ... 0x7F: return .uint(UInt64(marker))
        case 0x80 ... 0x8F: return try readMap(count: Int(marker & 0x0F), depth: depth)
        case 0x90 ... 0x9F: return try readArray(count: Int(marker & 0x0F), depth: depth)
        case 0xA0 ... 0xBF: return .string(try readString(count: Int(marker & 0x1F)))
        case 0xC0: return .nil
        case 0xC1: throw MsgPackDecodeError.invalidMarker(marker)
        case 0xC2: return .bool(false)
        case 0xC3: return .bool(true)
        case 0xC4: return .binary(try readBytes(Int(try readUInt8())))
        case 0xC5: return .binary(try readBytes(Int(try readBig(UInt16.self))))
        case 0xC6: return .binary(try readBytes(Int(try readBig(UInt32.self))))
        case 0xC7: return try readExt(count: Int(try readUInt8()))
        case 0xC8: return try readExt(count: Int(try readBig(UInt16.self)))
        case 0xC9: return try readExt(count: Int(try readBig(UInt32.self)))
        case 0xCA: return .float(Double(Float(bitPattern: try readBig(UInt32.self))))
        case 0xCB: return .float(Double(bitPattern: try readBig(UInt64.self)))
        case 0xCC: return .uint(UInt64(try readUInt8()))
        case 0xCD: return .uint(UInt64(try readBig(UInt16.self)))
        case 0xCE: return .uint(UInt64(try readBig(UInt32.self)))
        case 0xCF: return .uint(try readBig(UInt64.self))
        case 0xD0: return .int(Int64(Int8(bitPattern: try readUInt8())))
        case 0xD1: return .int(Int64(Int16(bitPattern: try readBig(UInt16.self))))
        case 0xD2: return .int(Int64(Int32(bitPattern: try readBig(UInt32.self))))
        case 0xD3: return .int(Int64(bitPattern: try readBig(UInt64.self)))
        case 0xD4: return try readExt(count: 1)
        case 0xD5: return try readExt(count: 2)
        case 0xD6: return try readExt(count: 4)
        case 0xD7: return try readExt(count: 8)
        case 0xD8: return try readExt(count: 16)
        case 0xD9: return .string(try readString(count: Int(try readUInt8())))
        case 0xDA: return .string(try readString(count: Int(try readBig(UInt16.self))))
        case 0xDB: return .string(try readString(count: Int(try readBig(UInt32.self))))
        case 0xDC: return try readArray(count: Int(try readBig(UInt16.self)), depth: depth)
        case 0xDD: return try readArray(count: Int(try readBig(UInt32.self)), depth: depth)
        case 0xDE: return try readMap(count: Int(try readBig(UInt16.self)), depth: depth)
        case 0xDF: return try readMap(count: Int(try readBig(UInt32.self)), depth: depth)
        default: return .int(Int64(Int8(bitPattern: marker)))  // negative fixint 0xE0...0xFF
        }
    }

    private mutating func readArray(count: Int, depth: Int) throws -> MsgPackValue {
        // Every element takes at least one byte, so this bound stops huge reservations.
        try requireAvailable(count)
        var items: [MsgPackValue] = []
        items.reserveCapacity(count)
        for _ in 0 ..< count { items.append(try readValue(depth: depth + 1)) }
        return .array(items)
    }

    private mutating func readMap(count: Int, depth: Int) throws -> MsgPackValue {
        try requireAvailable(count.multipliedReportingOverflow(by: 2).partialValue)
        var pairs: [(MsgPackValue, MsgPackValue)] = []
        pairs.reserveCapacity(count)
        for _ in 0 ..< count {
            let key = try readValue(depth: depth + 1)
            let value = try readValue(depth: depth + 1)
            pairs.append((key, value))
        }
        return .map(pairs)
    }

    private mutating func readString(count: Int) throws -> String {
        try requireAvailable(count)
        let s = String(decoding: bytes[offset ..< offset + count], as: UTF8.self)
        offset += count
        return s
    }

    private mutating func readExt(count: Int) throws -> MsgPackValue {
        let type = Int8(bitPattern: try readUInt8())
        return .ext(type: type, data: try readBytes(count))
    }

    private mutating func readBytes(_ count: Int) throws -> [UInt8] {
        try requireAvailable(count)
        let out = Array(bytes[offset ..< offset + count])
        offset += count
        return out
    }

    private mutating func readByte() throws -> UInt8 {
        try requireAvailable(1)
        defer { offset += 1 }
        return bytes[offset]
    }

    private mutating func readUInt8() throws -> UInt8 { try readByte() }

    private mutating func readBig<T: FixedWidthInteger & UnsignedInteger>(_: T.Type) throws -> T {
        let size = MemoryLayout<T>.size
        try requireAvailable(size)
        var value: T = 0
        for i in 0 ..< size { value = (value << 8) | T(bytes[offset + i]) }
        offset += size
        return value
    }

    private func requireAvailable(_ count: Int) throws {
        if count < 0 || count > bytes.count - offset { throw MsgPackDecodeError.truncated }
    }
}

/// Collects bytes as they arrive from a stream and hands out complete values.
public struct MsgPackStreamDecoder {
    private var buffer: [UInt8] = []
    private var start = 0

    public init() {}

    /// Bytes received but not yet decoded into a value.
    public var pendingByteCount: Int { buffer.count - start }

    public mutating func append<C: Collection>(_ bytes: C) where C.Element == UInt8 {
        buffer.append(contentsOf: bytes)
    }

    /// Returns the next complete value, or nil if more bytes are needed.
    /// Throws for input that can never become valid.
    public mutating func next() throws -> MsgPackValue? {
        var decoder = MsgPackDecoder(bytes: buffer, offset: start)
        do {
            let value = try decoder.next()
            start = decoder.offset
            compactIfNeeded()
            return value
        } catch MsgPackDecodeError.truncated {
            return nil
        }
    }

    private mutating func compactIfNeeded() {
        if start == buffer.count {
            buffer.removeAll(keepingCapacity: true)
            start = 0
        } else if start > 64 * 1024 && start > buffer.count / 2 {
            buffer.removeFirst(start)
            start = 0
        }
    }
}
