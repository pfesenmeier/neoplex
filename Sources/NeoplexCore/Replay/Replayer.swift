/// Turns a recording back into rpc messages and redraw batches.
public enum Replayer {
    public struct Message: Sendable {
        public var direction: Recording.Direction
        /// Nanoseconds since the recording started, of the chunk that completed this message.
        public var timestamp: UInt64
        public var message: RPCMessage
    }

    /// Decodes every rpc message in the recording, in order.
    public static func messages(from entries: [Recording.Entry]) throws -> [Message] {
        var decoders: [Recording.Direction: MsgPackStreamDecoder] = [.fromNvim: .init(), .toNvim: .init()]
        var out: [Message] = []
        for entry in entries {
            decoders[entry.direction]!.append(entry.bytes)
            while true {
                let value: MsgPackValue?
                do {
                    value = try decoders[entry.direction]!.next()
                } catch let error as MsgPackDecodeError {
                    throw RPCError.corruptStream(error)
                }
                guard let value else { break }
                out.append(Message(direction: entry.direction, timestamp: entry.timestamp, message: try RPCMessage(value)))
            }
        }
        return out
    }

    /// The redraw batches nvim sent, each ending with `.flush`, with the time
    /// of the flush. Events after the last flush are dropped.
    public static func redrawBatches(from entries: [Recording.Entry]) throws -> [(timestamp: UInt64, events: [RedrawEvent])] {
        var batcher = RedrawBatcher()
        var out: [(UInt64, [RedrawEvent])] = []
        for m in try messages(from: entries) where m.direction == .fromNvim {
            guard case let .notification("redraw", params) = m.message else { continue }
            for batch in batcher.add(RedrawEvent.decode(redrawParams: params)) {
                out.append((m.timestamp, batch))
            }
        }
        return out
    }
}
