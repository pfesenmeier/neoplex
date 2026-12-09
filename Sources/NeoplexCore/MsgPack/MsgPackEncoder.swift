/// Encodes values into msgpack bytes, always picking the smallest format.
public struct MsgPackEncoder {
    public private(set) var bytes: [UInt8] = []

    public init() {}

    public static func encode(_ value: MsgPackValue) -> [UInt8] {
        var encoder = MsgPackEncoder()
        encoder.write(value)
        return encoder.bytes
    }

    public mutating func write(_ value: MsgPackValue) {
        switch value {
        case .nil: bytes.append(0xC0)
        case let .bool(b): bytes.append(b ? 0xC3 : 0xC2)
        case let .int(i): writeInt(i)
        case let .uint(u): writeUInt(u)
        case let .float(d):
            bytes.append(0xCB)
            appendBigEndian(d.bitPattern)
        case let .string(s):
            let utf8 = Array(s.utf8)
            writeStringHeader(utf8.count)
            bytes.append(contentsOf: utf8)
        case let .binary(b):
            writeLengthHeader(b.count, small: 0xC4, medium: 0xC5, large: 0xC6)
            bytes.append(contentsOf: b)
        case let .array(items):
            if items.count < 16 {
                bytes.append(0x90 | UInt8(items.count))
            } else {
                writeLengthHeader(items.count, small: nil, medium: 0xDC, large: 0xDD)
            }
            for item in items { write(item) }
        case let .map(pairs):
            if pairs.count < 16 {
                bytes.append(0x80 | UInt8(pairs.count))
            } else {
                writeLengthHeader(pairs.count, small: nil, medium: 0xDE, large: 0xDF)
            }
            for (k, v) in pairs {
                write(k)
                write(v)
            }
        case let .ext(type, data):
            switch data.count {
            case 1: bytes.append(0xD4)
            case 2: bytes.append(0xD5)
            case 4: bytes.append(0xD6)
            case 8: bytes.append(0xD7)
            case 16: bytes.append(0xD8)
            default: writeLengthHeader(data.count, small: 0xC7, medium: 0xC8, large: 0xC9)
            }
            bytes.append(UInt8(bitPattern: type))
            bytes.append(contentsOf: data)
        }
    }

    private mutating func writeInt(_ i: Int64) {
        if i >= 0 { return writeUInt(UInt64(i)) }
        switch i {
        case -32 ..< 0: bytes.append(UInt8(bitPattern: Int8(i)))
        case Int64(Int8.min) ..< -32:
            bytes.append(0xD0)
            bytes.append(UInt8(bitPattern: Int8(i)))
        case Int64(Int16.min) ..< Int64(Int8.min):
            bytes.append(0xD1)
            appendBigEndian(UInt16(bitPattern: Int16(i)))
        case Int64(Int32.min) ..< Int64(Int16.min):
            bytes.append(0xD2)
            appendBigEndian(UInt32(bitPattern: Int32(i)))
        default:
            bytes.append(0xD3)
            appendBigEndian(UInt64(bitPattern: i))
        }
    }

    private mutating func writeUInt(_ u: UInt64) {
        switch u {
        case 0 ..< 0x80: bytes.append(UInt8(u))
        case 0x80 ... 0xFF:
            bytes.append(0xCC)
            bytes.append(UInt8(u))
        case 0x100 ... 0xFFFF:
            bytes.append(0xCD)
            appendBigEndian(UInt16(u))
        case 0x1_0000 ... 0xFFFF_FFFF:
            bytes.append(0xCE)
            appendBigEndian(UInt32(u))
        default:
            bytes.append(0xCF)
            appendBigEndian(u)
        }
    }

    private mutating func writeStringHeader(_ count: Int) {
        if count < 32 {
            bytes.append(0xA0 | UInt8(count))
        } else {
            writeLengthHeader(count, small: 0xD9, medium: 0xDA, large: 0xDB)
        }
    }

    /// Writes an 8, 16 or 32 bit length with the given marker bytes.
    private mutating func writeLengthHeader(_ count: Int, small: UInt8?, medium: UInt8, large: UInt8) {
        if let small, count <= 0xFF {
            bytes.append(small)
            bytes.append(UInt8(count))
        } else if count <= 0xFFFF {
            bytes.append(medium)
            appendBigEndian(UInt16(count))
        } else {
            bytes.append(large)
            appendBigEndian(UInt32(count))
        }
    }

    private mutating func appendBigEndian<T: FixedWidthInteger>(_ value: T) {
        withUnsafeBytes(of: value.bigEndian) { bytes.append(contentsOf: $0) }
    }
}
