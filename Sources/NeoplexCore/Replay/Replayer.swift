/// Turns a recording back into rpc messages and redraw batches.
public enum Replayer {
    public struct Message: Sendable {
        public var direction: Recording.Direction
        /// Nanoseconds since the recording started, of the chunk that completed this message.
        public var timestamp: UInt64
        public var message: RPCMessage
        /// Which connection this message belongs to, counting the
        /// connection entries before it (0 before the first).
        public var connection: Int
    }

    public struct Batch: Sendable {
        /// The time of the flush.
        public var timestamp: UInt64
        public var events: [RedrawEvent]
        /// As in `Message`. A batch from a new connection starts from an empty model.
        public var connection: Int
    }

    /// The server addresses of the connection entries, in order.
    public static func connections(in entries: [Recording.Entry]) -> [String] {
        entries.filter { $0.direction == .connection }.map { String(decoding: $0.bytes, as: UTF8.self) }
    }

    /// Decodes every rpc message in the recording, in order.
    public static func messages(from entries: [Recording.Entry]) throws -> [Message] {
        var decoders: [Recording.Direction: MsgPackStreamDecoder] = [.fromNvim: .init(), .toNvim: .init()]
        var out: [Message] = []
        var connection = 0
        for entry in entries {
            if entry.direction == .connection {
                // A new rpc stream in both directions.
                connection += 1
                decoders = [.fromNvim: .init(), .toNvim: .init()]
                continue
            }
            decoders[entry.direction]!.append(entry.bytes)
            while true {
                let value: MsgPackValue?
                do {
                    value = try decoders[entry.direction]!.next()
                } catch let error as MsgPackDecodeError {
                    throw RPCError.corruptStream(error)
                }
                guard let value else { break }
                out.append(Message(direction: entry.direction, timestamp: entry.timestamp, message: try RPCMessage(value), connection: connection))
            }
        }
        return out
    }

    /// The redraw batches nvim sent, each ending with `.flush`, with the time
    /// of the flush. Events after the last flush of each connection are dropped.
    public static func redrawBatches(from entries: [Recording.Entry]) throws -> [Batch] {
        var batcher = RedrawBatcher()
        var out: [Batch] = []
        var connection = 0
        for m in try messages(from: entries) where m.direction == .fromNvim {
            if m.connection != connection {
                connection = m.connection
                batcher = RedrawBatcher()
            }
            guard case let .notification("redraw", params) = m.message else { continue }
            for batch in batcher.add(RedrawEvent.decode(redrawParams: params)) {
                out.append(Batch(timestamp: m.timestamp, events: batch, connection: connection))
            }
        }
        return out
    }
}
