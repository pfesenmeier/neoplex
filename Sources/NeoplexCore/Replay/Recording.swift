import Foundation

/// The raw bytes of one nvim session, for replaying bugs as tests.
///
/// File layout (all integers big-endian):
///
///     magic    "NPLXREC" + version byte (2; version 1 files have no
///              connection entries and still read)
///     entries  direction: UInt8      0 = from nvim, 1 = to nvim,
///                                    2 = a new connection starts here
///                                        (bytes: the server address)
///              timestamp: UInt64     nanoseconds since the recording started
///              length:    UInt32
///              bytes:     [UInt8]    exactly as read or written
public enum Recording {
    public static let magic: [UInt8] = Array("NPLXREC".utf8) + [2]
    static let readableVersions: Set<UInt8> = [1, 2]

    public enum Direction: UInt8, Sendable {
        case fromNvim = 0
        case toNvim = 1
        /// Marks a reattach (`:restart`, `:connect`). Later bytes belong to a
        /// new rpc stream.
        case connection = 2
    }

    public struct Entry: Sendable, Equatable {
        public var direction: Direction
        public var timestamp: UInt64
        public var bytes: [UInt8]

        public init(direction: Direction, timestamp: UInt64, bytes: [UInt8]) {
            self.direction = direction
            self.timestamp = timestamp
            self.bytes = bytes
        }
    }

    public enum ReadError: Error, CustomStringConvertible {
        case notARecording
        case truncated(entry: Int)
        case unknownDirection(entry: Int, byte: UInt8)

        public var description: String {
            switch self {
            case .notARecording: return "not a neoplex recording (bad magic)"
            case let .truncated(entry): return "recording ends in the middle of entry \(entry)"
            case let .unknownDirection(entry, byte): return "entry \(entry) has unknown direction byte \(byte); the recording is corrupt"
            }
        }
    }

    public static func encode(_ entry: Entry) -> [UInt8] {
        var out: [UInt8] = [entry.direction.rawValue]
        out.reserveCapacity(13 + entry.bytes.count)
        withUnsafeBytes(of: entry.timestamp.bigEndian) { out.append(contentsOf: $0) }
        withUnsafeBytes(of: UInt32(entry.bytes.count).bigEndian) { out.append(contentsOf: $0) }
        out.append(contentsOf: entry.bytes)
        return out
    }

    /// Parses a whole recording. A cut-off final entry (the app was killed while
    /// writing) is dropped rather than failing the whole file. An unknown
    /// direction byte is corruption, not a cut-off, and always throws.
    public static func decode(_ data: [UInt8], allowTruncatedTail: Bool = true) throws -> [Entry] {
        guard data.count >= magic.count, data.starts(with: magic.dropLast()),
              readableVersions.contains(data[magic.count - 1])
        else { throw ReadError.notARecording }
        var entries: [Entry] = []
        var i = magic.count
        func readBig<T: FixedWidthInteger>(_: T.Type) -> T? {
            let size = MemoryLayout<T>.size
            guard data.count - i >= size else { return nil }
            var v: T = 0
            for k in 0 ..< size { v = (v << 8) | T(data[i + k]) }
            i += size
            return v
        }
        while i < data.count {
            let dirByte = data[i]
            i += 1
            guard let direction = Direction(rawValue: dirByte) else {
                throw ReadError.unknownDirection(entry: entries.count, byte: dirByte)
            }
            guard let timestamp = readBig(UInt64.self), let length = readBig(UInt32.self),
                  data.count - i >= Int(length)
            else {
                if allowTruncatedTail { break }
                throw ReadError.truncated(entry: entries.count)
            }
            entries.append(Entry(direction: direction, timestamp: timestamp, bytes: Array(data[i ..< i + Int(length)])))
            i += Int(length)
        }
        return entries
    }

    public static func read(contentsOf url: URL) throws -> [Entry] {
        try decode(Array(try Data(contentsOf: url)))
    }
}

/// Appends entries to a recording file. Safe to call from any thread.
public final class RecordingWriter: @unchecked Sendable {
    private let handle: FileHandle
    private let lock = NSLock()
    private let start = DispatchTime.now().uptimeNanoseconds

    public init(url: URL) throws {
        FileManager.default.createFile(atPath: url.path, contents: nil)
        handle = try FileHandle(forWritingTo: url)
        try handle.truncate(atOffset: 0)
        try handle.write(contentsOf: Recording.magic)
    }

    deinit { try? handle.close() }

    public func record(_ direction: Recording.Direction, _ bytes: [UInt8]) {
        let entry = Recording.Entry(
            direction: direction,
            timestamp: DispatchTime.now().uptimeNanoseconds - start,
            bytes: bytes)
        lock.withLock { try? handle.write(contentsOf: Recording.encode(entry)) }
    }

    /// Marks the start of a new connection, so replay starts a new stream.
    public func markConnection(address: String) {
        record(.connection, Array(address.utf8))
    }

    public func close() {
        lock.withLock { try? handle.close() }
    }
}
