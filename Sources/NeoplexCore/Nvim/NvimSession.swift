import Foundation

/// A window's tie to nvim, which outlives any one connection.
///
/// Starts with one `NvimClient` and replaces it when nvim asks: on
/// `restart` it waits for the old channel to close and attaches to the new
/// server; on `connect` it attaches to the other server at once. A closed
/// channel only ends the session when neither came first.
///
/// All state lives on one serial queue, which every client delivers its
/// events on, so events from consecutive connections stay in order.
public final class NvimSession: @unchecked Sendable {
    public enum Event: Sendable {
        /// A redraw batch. `fresh` marks the first batch of a new connection:
        /// start from an empty model before applying it.
        case redraw([RedrawEvent], fresh: Bool)
        case notification(method: String, params: [MsgPackValue])
        case stderr(String)
        /// nvim asked this UI to move; the attach is under way.
        case moving(Move)
        /// A move finished and the UI is attached to the new server.
        case attached(Attachment)
        /// A move failed. Nothing is attached until `connect(to:)` is called.
        case attachFailed(AttachFailure)
        /// The connection closed with no move pending. Nothing is attached.
        case ended(NvimClient.Disconnect)
    }

    public enum Move: Sendable, Equatable {
        case restart(address: String)
        case connect(address: String)
    }

    public struct Attachment: Sendable {
        public var address: String?
        public var version: NvimVersion
    }

    public struct AttachFailure: Sendable, CustomStringConvertible {
        public var address: String
        public var message: String
        /// The server attached before, when it is still running, to go back to.
        public var previous: String?

        public var description: String { "Could not attach to \(address): \(message)" }
    }

    /// How long a restarted server gets to start listening.
    static let restartRetry: Duration = .seconds(10)
    static let connectRetry: Duration = .seconds(2)

    private let template: NvimClient.Options
    private let handler: @Sendable (Event) -> Void
    private let queue = DispatchQueue(label: "neoplex.session.model")
    private let recorder: RecordingWriter?

    private let lock = NSLock()
    // Under `lock`, so other threads can read them.
    private var _current: NvimClient?
    private var _size: (columns: Int, rows: Int)
    private var _requestHandler: RPCConnection.RequestHandler?
    private var _focused: Bool?
    /// Addresses of servers this session started (directly or by
    /// `:restart`). Closing the window quits those and detaches from others.
    private var owned: Set<String> = []

    // Only touched on `queue`.
    private var generation = 0
    private var attaching = false
    private var closedWhileAttaching: NvimClient.Disconnect?
    private var pendingRestart: (address: String, config: MsgPackValue)?
    private var freshNext = false
    /// The server before the last `connect`, to offer going back to.
    private var previous: (address: String, info: NvimClient.ServerInfo?)?

    /// - Parameters:
    ///   - options: the first connection (spawned, or `server` for
    ///     `--server`); later connections copy everything but the address.
    ///   - handler: receives every event, in order, on the session's queue.
    public init(options: NvimClient.Options, handler: @escaping @Sendable (Event) -> Void) throws {
        template = options
        self.handler = handler
        _size = (options.columns, options.rows)
        recorder = try options.recorder ?? options.recordURL.map { try RecordingWriter(url: $0) }
    }

    /// The client of the current connection, nil while moving or after the end.
    public var current: NvimClient? { lock.withLock { _current } }

    /// Whether the current server is one this session started, so closing
    /// the window should quit it rather than detach.
    public var ownsServer: Bool {
        lock.withLock {
            guard let client = _current else { return false }
            if client.process != nil { return true }
            return client.address.map(owned.contains) ?? false
        }
    }

    /// Handles requests from every connection's server.
    public func setRequestHandler(_ handler: RPCConnection.RequestHandler?) {
        let client = lock.withLock {
            _requestHandler = handler
            return _current
        }
        client?.setRequestHandler(handler)
    }

    /// Remembers the grid size for the next attach and asks the current server for it.
    public func tryResize(columns: Int, rows: Int) {
        let client = lock.withLock {
            _size = (columns, rows)
            return _current
        }
        client?.tryResize(columns: columns, rows: rows)
    }

    /// Attaches the first connection. Throws what `NvimClient.start` throws.
    @discardableResult
    public func start() async throws -> NvimVersion {
        let client = queue.sync { makeClient(server: template.server, chanConfig: [], retry: .zero) }
        do {
            let version = try await client.start()
            queue.sync { finishAttach(client) }
            lock.withLock {
                if template.server == nil, let address = client.address { owned.insert(address) }
            }
            return version
        } catch {
            queue.sync {
                attaching = false
                lock.withLock { _current = nil }
            }
            throw error
        }
    }

    /// Moves to another server. With a server attached this runs
    /// `:connect <address>` there, so nvim's own rules about stopping or
    /// keeping the old server apply. Without one it attaches directly.
    public func connect(to address: String) {
        if let client = current {
            client.commandAsCurrentUI("connect " + Self.escapeCommandArgument(address))
            return
        }
        queue.async { self.attach(to: address, move: .connect(address: address), chanConfig: [("addr", .string(address))], retry: Self.connectRetry) }
    }

    /// Detaches this UI and leaves the server running. `ended(.detached)`
    /// follows once the server has closed the channel.
    public func detach() {
        current?.commandAsCurrentUI("detach")
    }

    /// Tells the current server, and each one attached later, whether the window has focus.
    public func setFocus(_ focused: Bool) {
        let client = lock.withLock {
            _focused = focused
            return _current
        }
        client?.setFocus(focused)
    }

    /// Ends the current connection without asking nvim (see `NvimClient.terminate`).
    public func terminate() {
        current?.terminate()
    }

    /// Escapes an address for an Ex command line.
    static func escapeCommandArgument(_ s: String) -> String {
        var out = ""
        for c in s {
            if c == " " || c == "\\" || c == "|" || c == "\"" || c == "%" || c == "#" { out.append("\\") }
            out.append(c)
        }
        return out
    }

    // MARK: On the queue

    private func makeClient(server: String?, chanConfig: [(String, MsgPackValue)], retry: Duration) -> NvimClient {
        dispatchPrecondition(condition: .onQueue(queue))
        generation += 1
        let gen = generation
        var options = template
        options.server = server
        options.chanConfig = chanConfig
        options.connectRetry = retry
        options.recorder = recorder
        options.recordURL = nil
        options.queue = queue
        let (size, requestHandler) = lock.withLock { (_size, _requestHandler) }
        options.columns = size.columns
        options.rows = size.rows
        if server != nil {
            // Files and arguments only apply to a spawned nvim.
            options.files = []
        }
        // Only fails when opening the recording, which is done above.
        let client = try! NvimClient(options: options) { [weak self] event in
            self?.route(event, from: gen)
        }
        client.setRequestHandler(requestHandler)
        attaching = true
        closedWhileAttaching = nil
        pendingRestart = nil
        lock.withLock { _current = client }
        return client
    }

    private func finishAttach(_ client: NvimClient) {
        attaching = false
        if let focused = lock.withLock({ _focused }) { client.setFocus(focused) }
        if let disconnect = closedWhileAttaching {
            closedWhileAttaching = nil
            end(disconnect)
        }
    }

    private func attach(to address: String, move: Move, chanConfig: [(String, MsgPackValue)], retry: Duration) {
        dispatchPrecondition(condition: .onQueue(queue))
        let client = makeClient(server: address, chanConfig: chanConfig, retry: retry)
        let gen = generation
        freshNext = true
        let keepOwnership: Bool
        if case .restart = move { keepOwnership = true } else { keepOwnership = false }
        Task {
            do {
                let version = try await client.start()
                self.queue.async {
                    guard gen == self.generation else { return }
                    if keepOwnership, let name = client.address {
                        _ = self.lock.withLock { self.owned.insert(name) }
                    }
                    self.handler(.attached(Attachment(address: client.address, version: version)))
                    self.finishAttach(client)
                }
            } catch {
                self.queue.async {
                    guard gen == self.generation else { return }
                    self.attaching = false
                    self.lock.withLock { self._current = nil }
                    self.handler(.attachFailed(AttachFailure(
                        address: address, message: "\(error)", previous: self.previousIfRunning())))
                }
            }
        }
    }

    private func route(_ event: NvimClient.Event, from gen: Int) {
        dispatchPrecondition(condition: .onQueue(queue))
        // A client that was replaced has nothing more to say.
        guard gen == generation else { return }
        switch event {
        case let .redraw(batch):
            handler(.redraw(batch, fresh: freshNext))
            freshNext = false
        case let .notification(method, params):
            handler(.notification(method: method, params: params))
        case let .stderr(line):
            handler(.stderr(line))
        case let .restart(address, config):
            pendingRestart = (address, config)
            handler(.moving(.restart(address: address)))
        case let .connect(address):
            let old = lock.withLock { _current }
            if let old, let name = old.address { previous = (name, old.serverInfo) }
            handler(.moving(.connect(address: address)))
            // nvim has already detached this UI from the old server.
            attach(to: address, move: .connect(address: address),
                   chanConfig: [("addr", .string(address))], retry: Self.connectRetry)
        case let .closed(disconnect):
            if let restart = pendingRestart {
                // The old server has exited; the new one is starting.
                let config = restart.config.mapValue?.compactMap { key, value in key.stringValue.map { ($0, value) } } ?? []
                attach(to: restart.address, move: .restart(address: restart.address), chanConfig: config,
                       retry: Self.restartRetry)
            } else if attaching {
                // `start()` reports it, or `finishAttach` once it returns.
                closedWhileAttaching = disconnect
            } else {
                end(disconnect)
            }
        }
    }

    private func end(_ disconnect: NvimClient.Disconnect) {
        let old = lock.withLock {
            defer { _current = nil }
            return _current
        }
        // After a detach the server is still there to go back to.
        if let old, let name = old.address { previous = (name, old.serverInfo) }
        handler(.ended(disconnect))
    }

    /// The previous server's address, if it is still running here.
    private func previousIfRunning() -> String? {
        guard let previous else { return nil }
        if let info = previous.info, info.isLocal { return NvimClient.isAlive(pid: info.pid) ? previous.address : nil }
        return previous.address
    }
}
