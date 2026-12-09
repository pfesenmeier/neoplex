import Foundation

/// msgpack-rpc over any byte stream, in both directions.
///
/// The connection does no I/O itself. A transport feeds it bytes with
/// `receive(_:)` (always from one thread at a time) and gets bytes to write
/// through the `send` closure. That keeps it testable without a process.
///
/// Every request from the other side gets exactly one response: unknown
/// methods, and requests that arrive with no handler set, are answered with
/// an error.
public final class RPCConnection: @unchecked Sendable {
    public typealias Reply = @Sendable (Result<MsgPackValue, RPCError>) -> Void
    /// Handles a request from nvim. Must call `reply` exactly once, from any thread.
    public typealias RequestHandler = @Sendable (_ method: String, _ params: [MsgPackValue], _ reply: @escaping Reply) -> Void
    public typealias NotificationHandler = @Sendable (_ method: String, _ params: [MsgPackValue]) -> Void

    private let send: @Sendable ([UInt8]) -> Void
    private let lock = NSLock()
    private var nextID: UInt32 = 1
    private var pending: [UInt32: Reply] = [:]
    private var closed = false
    private var requestHandler: RequestHandler?
    private var notificationHandler: NotificationHandler?

    // Only touched from the thread that calls receive(_:).
    private var decoder = MsgPackStreamDecoder()

    public init(send: @escaping @Sendable ([UInt8]) -> Void) {
        self.send = send
    }

    public func setRequestHandler(_ handler: RequestHandler?) {
        lock.withLock { requestHandler = handler }
    }

    public func setNotificationHandler(_ handler: NotificationHandler?) {
        lock.withLock { notificationHandler = handler }
    }

    // MARK: Outgoing

    /// Sends a request. `completion` runs on the receiving thread, or on the
    /// calling thread if the connection is already closed.
    public func request(_ method: String, _ params: [MsgPackValue] = [], completion: @escaping Reply) {
        let id: UInt32? = lock.withLock {
            guard !closed else { return nil }
            let id = nextID
            nextID = nextID == UInt32.max ? 1 : nextID + 1
            pending[id] = completion
            return id
        }
        guard let id else { return completion(.failure(.connectionClosed)) }
        send(RPCMessage.request(id: id, method: method, params: params).encoded)
    }

    public func request(_ method: String, _ params: [MsgPackValue] = []) async throws -> MsgPackValue {
        try await withCheckedThrowingContinuation { continuation in
            request(method, params) { continuation.resume(with: $0) }
        }
    }

    public func notify(_ method: String, _ params: [MsgPackValue] = []) {
        guard !lock.withLock({ closed }) else { return }
        send(RPCMessage.notification(method: method, params: params).encoded)
    }

    // MARK: Incoming

    /// Feeds bytes read from the stream. Throws `RPCError.corruptStream` if the
    /// stream can no longer be decoded; the caller should then close.
    public func receive<C: Collection>(_ bytes: C) throws where C.Element == UInt8 {
        decoder.append(bytes)
        while true {
            let value: MsgPackValue?
            do {
                value = try decoder.next()
            } catch let error as MsgPackDecodeError {
                throw RPCError.corruptStream(error)
            }
            guard let value else { return }
            dispatch(value)
        }
    }

    /// Fails every pending request. Later requests fail at once.
    public func close() {
        let waiting: [Reply] = lock.withLock {
            closed = true
            defer { pending.removeAll() }
            return Array(pending.values)
        }
        for reply in waiting { reply(.failure(.connectionClosed)) }
    }

    private func dispatch(_ value: MsgPackValue) {
        let message: RPCMessage
        do {
            message = try RPCMessage(value)
        } catch {
            // A malformed message from nvim is a bug on its side. Answer it if it
            // looks like a request, so nvim doesn't wait forever.
            if value[0]?.int64Value == 0, let id = value[1]?.int64Value.flatMap(UInt32.init(exactly:)) {
                respond(id: id, .failure(.invalidMessage(value)))
            }
            return
        }

        switch message {
        case let .response(id, error, result):
            let reply = lock.withLock { pending.removeValue(forKey: id) }
            reply?(error.isNil ? .success(result) : .failure(.remote(error)))

        case let .notification(method, params):
            lock.withLock { notificationHandler }?(method, params)

        case let .request(id, method, params):
            guard let handler = lock.withLock({ requestHandler }) else {
                respond(id: id, .failure(.remote(RPCError.errorObject("Unknown method: \(method)"))))
                return
            }
            handler(method, params) { [weak self] result in self?.respond(id: id, result) }
        }
    }

    private func respond(id: UInt32, _ result: Result<MsgPackValue, RPCError>) {
        // A reply that comes after the connection closed has nobody to go to.
        guard !lock.withLock({ closed }) else { return }
        let message: RPCMessage
        switch result {
        case let .success(value):
            message = .response(id: id, error: .nil, result: value)
        case let .failure(.remote(error)):
            message = .response(id: id, error: error, result: .nil)
        case let .failure(error):
            message = .response(id: id, error: RPCError.errorObject(error.description), result: .nil)
        }
        send(message.encoded)
    }
}
