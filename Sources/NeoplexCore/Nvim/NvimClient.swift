import Foundation

#if canImport(Darwin)
import Darwin
#elseif canImport(Glibc)
import Glibc
#endif

/// One connection to nvim, turned into typed redraw batches: either an
/// `nvim --embed` child over stdio, or a running server over its socket.
///
/// This is the platform-independent half of a window's Session: transport,
/// rpc, startup handshake and event batching. Events are delivered in order
/// on a serial queue (the "model queue" in docs/architecture.md).
/// `NvimSession` replaces one client with the next on `:restart` and `:connect`.
public final class NvimClient: @unchecked Sendable {
    public struct Options: Sendable {
        /// The nvim to spawn with `--embed`. Unused when `server` is set.
        public var executable: URL?
        /// Attach to the server at this address instead of spawning nvim.
        public var server: String?
        /// Files to open, passed after `--`.
        public var files: [String] = []
        public var environment: [String: String] = [:]
        public var workingDirectory: URL?
        /// Records every byte. Ignored when `recorder` is set.
        public var recordURL: URL?
        /// A recording shared by every connection of a session.
        public var recorder: RecordingWriter?
        public var columns = 80
        public var rows = 24
        /// Extra arguments for nvim, before the file list (tests use `--clean`).
        public var extraArguments: [String] = []
        /// Attach to an nvim older than `NvimVersion.minimum` anyway, for development.
        public var allowOlderNvim = false
        /// Install `ClipboardProvider` before attaching. The client must then
        /// answer its requests (see `setRequestHandler`).
        public var installClipboard = false
        /// Channel properties to set with `nvim_chan_set` before attaching
        /// (0.13+): the `restart` event's config, or `addr` after `:connect`.
        public var chanConfig: [(String, MsgPackValue)] = []
        /// How long to keep retrying a socket that isn't listening yet.
        public var connectRetry: Duration = .zero
        /// Deliver events on this queue. Clients of one session share it, so
        /// their events stay in order.
        public var queue: DispatchQueue?

        public init(executable: URL, environment: [String: String]) {
            self.executable = executable
            self.environment = environment
        }

        public init(server: String) {
            self.server = server
        }
    }

    public enum Event: Sendable {
        /// One complete redraw batch, ending with `.flush`.
        case redraw([RedrawEvent])
        /// Any notification other than `redraw`.
        case notification(method: String, params: [MsgPackValue])
        /// A line nvim wrote to stderr.
        case stderr(String)
        /// `:restart`. Attach to `address` once this connection closes.
        case restart(address: String, chanConfig: MsgPackValue)
        /// `:connect`. nvim has detached this UI; attach to `address`.
        case connect(address: String)
        /// The connection ended. Always the last event.
        case closed(Disconnect)
    }

    /// How a connection ended.
    public enum Disconnect: Sendable, Equatable, CustomStringConvertible {
        /// The server process ended. For a child the status is the real one;
        /// for a server reached over a socket it is `v:exiting`.
        case exited(NvimExit)
        /// The channel closed and the server is still running (`:detach`).
        case detached
        /// The channel closed and the server is gone without saying it was
        /// exiting, or can't be checked (a remote server).
        case lost

        /// True for `:q`, `:qa` and `:detach`.
        public var isClean: Bool {
            switch self {
            case let .exited(exit): return exit.isClean
            case .detached: return true
            case .lost: return false
            }
        }

        public var description: String {
            switch self {
            case let .exited(exit): return "nvim \(exit)"
            case .detached: return "detached from nvim"
            case .lost: return "lost the connection to nvim"
            }
        }
    }

    public enum StartError: Error, CustomStringConvertible {
        case tooOld(found: NvimVersion, required: NvimVersion)
        case unreadableAPIInfo
        case exitedDuringStartup(NvimExit?)
        case closedDuringStartup
        case rpc(RPCError)

        public var description: String {
            switch self {
            case let .tooOld(found, required): return "nvim \(found) is too old; Neoplex needs \(required) or newer"
            case .unreadableAPIInfo: return "could not read the nvim version from nvim_get_api_info"
            case let .exitedDuringStartup(exit): return "nvim exited during startup" + (exit.map { " (\($0))" } ?? "")
            case .closedDuringStartup: return "the server closed the connection during startup"
            case let .rpc(error): return "nvim did not start: \(error)"
            }
        }
    }

    /// What the server said about itself while attaching.
    public struct ServerInfo: Sendable, Equatable {
        public var pid: Int32
        public var hostname: String
        /// `v:servername`: the address other clients reach it at.
        public var servername: String

        /// True when the server runs on this machine, so its pid can be checked.
        public var isLocal: Bool { hostname == NvimClient.localHostname }
    }

    public let options: Options
    /// The child, for `--embed` connections.
    public let process: NvimProcess?
    public let socket: NvimSocket?
    public let rpc: RPCConnection

    private let queue: DispatchQueue
    private let handler: @Sendable (Event) -> Void
    private let recorder: RecordingWriter?
    private let ownsRecorder: Bool

    // Only touched on `queue`.
    private var batcher = RedrawBatcher()

    private let lock = NSLock()
    private var _channelID: Int64?
    private var _info: ServerInfo?
    /// `v:exiting` from the server's VimLeave, when it got that far.
    private var leavingCode: Int32?

    /// This client's channel in nvim, known once `start()` has read the api info.
    public var channelID: Int64? { lock.withLock { _channelID } }
    /// Known once `start()` succeeded.
    public var serverInfo: ServerInfo? { lock.withLock { _info } }
    /// The address other clients can reach this server at, once attached.
    public var address: String? { options.server ?? serverInfo?.servername }

    /// Sent from the server's VimLeave, so a close after it is an exit and not a crash.
    static let leavingMethod = "neoplex.leaving"

    /// - Parameter handler: receives every event, in order, on the model queue.
    public init(options: Options, handler: @escaping @Sendable (Event) -> Void) throws {
        self.options = options
        self.handler = handler
        if let shared = options.recorder {
            recorder = shared
            ownsRecorder = false
        } else {
            recorder = try options.recordURL.map { try RecordingWriter(url: $0) }
            ownsRecorder = true
        }
        let queue = options.queue ?? DispatchQueue(label: "neoplex.nvim.model")
        self.queue = queue

        // Set below; the close handlers only run after start().
        let closed = CloseRelay()
        if let server = options.server {
            let socket = NvimSocket(address: server, recorder: recorder) { closed.fire() }
            self.socket = socket
            process = nil
            rpc = socket.rpc
        } else {
            guard let executable = options.executable else {
                preconditionFailure("NvimClient.Options needs an executable or a server")
            }
            let arguments = ["--embed"] + options.extraArguments
                + (options.files.isEmpty ? [] : ["--"] + options.files)
            let process = NvimProcess(
                executable: executable,
                arguments: arguments,
                environment: options.environment,
                workingDirectory: options.workingDirectory,
                recorder: recorder,
                onStderr: { line in queue.async { handler(.stderr(line)) } },
                onClose: { closed.fire() })
            self.process = process
            socket = nil
            rpc = process.rpc
        }
        closed.action = { [weak self] in self?.connectionClosed() }

        rpc.setNotificationHandler { [weak self] method, params in
            guard let self else { return }
            // Decode on the read thread; apply in order on the model queue.
            if method == "redraw" {
                let events = RedrawEvent.decode(redrawParams: params)
                queue.async { self.applyRedraw(events) }
            } else if method == Self.leavingMethod {
                let code = params.first?.int64Value.flatMap { Int32(exactly: $0) } ?? 0
                lock.withLock { leavingCode = code }
            } else {
                queue.async { handler(.notification(method: method, params: params)) }
            }
        }
        // Until `setRequestHandler` is called, every request from nvim gets an
        // "Unknown method" error.
    }

    /// Keys that run `:confirm qa` from any mode, so unsaved buffers get a
    /// prompt. `<Cmd>` runs the command directly, so a user mapping of ":"
    /// can't break it.
    public static let confirmQuitKeys = #"<C-\><C-N><Cmd>confirm qa<CR>"#

    /// Sent by `quitKeys` when nvim is still running after `:confirm qa`,
    /// because the user picked Cancel or the quit failed.
    public static let quitCancelledMethod = "neoplex.quit_cancelled"

    /// Like `confirmQuitKeys`, but tells this client when the quit doesn't
    /// happen. A successful `:qa` exits inside `vim.cmd`, so the notification
    /// only runs when nvim keeps going. Running both in one `<Cmd>` keeps
    /// the confirm prompt from reading the notification as its answer.
    public var quitKeys: String {
        guard let channel = channelID else { return Self.confirmQuitKeys }
        return #"<C-\><C-N><Cmd>lua pcall(vim.cmd, 'confirm qa'); vim.rpcnotify("#
            + "\(channel), '\(Self.quitCancelledMethod)')<CR>"
    }

    /// Handles requests from nvim, such as the clipboard provider's. Runs on
    /// the RPC read thread; `reply` may be called later from any thread.
    public func setRequestHandler(_ handler: RPCConnection.RequestHandler?) {
        rpc.setRequestHandler(handler)
    }

    /// The command that attaches nvim's own TUI to this session, for comparing.
    public var compareCommand: String {
        "nvim --server \(shellQuote(address ?? "?")) --remote-ui"
    }

    /// Spawns or connects, checks the version and attaches as a UI.
    /// Returns the version once `nvim_ui_attach` has succeeded.
    @discardableResult
    public func start() async throws -> NvimVersion {
        if let process {
            try process.start()
            recorder?.markConnection(address: "embed")
        } else if let socket {
            // Mark first, so the bytes of this connection follow the marker.
            recorder?.markConnection(address: socket.address)
            try await socket.connect(retryFor: options.connectRetry)
        }
        do {
            // Requests, not notifications: a server that is still starting
            // holds requests until it is ready, but may drop notifications.
            let apiInfo = try await rpc.request("nvim_get_api_info")
            guard let version = NvimVersion(apiInfo: apiInfo) else { throw StartError.unreadableAPIInfo }
            let channel = apiInfo[0]?.int64Value
            lock.withLock { _channelID = channel }
            guard version >= NvimVersion.minimum || options.allowOlderNvim else {
                throw StartError.tooOld(found: version, required: NvimVersion.minimum)
            }
            if !options.chanConfig.isEmpty, version >= NvimVersion(major: 0, minor: 13, patch: 0) {
                let config = MsgPackValue.map(options.chanConfig.map { (.string($0.0), $0.1) })
                _ = try await rpc.request("nvim_chan_set", [0, config])
            }
            _ = try await rpc.request("nvim_set_client_info", [
                "neoplex",
                ["major": 0, "minor": 1, "patch": 0],
                "ui",
                [:],
                [:],
            ])
            let info = try await rpc.request("nvim_exec_lua", [.string(Self.attachLua), [.int(channel ?? 0)]])
            if let pid = info[0]?.int64Value, let hostname = info[1]?.stringValue, let name = info[2]?.stringValue {
                lock.withLock { _info = ServerInfo(pid: Int32(truncatingIfNeeded: pid), hostname: hostname, servername: name) }
            }
            if options.installClipboard {
                _ = try await rpc.request("nvim_exec_lua", [.string(ClipboardProvider.installLua), []])
            }
            _ = try await rpc.request("nvim_ui_attach", [
                .int(Int64(options.columns)),
                .int(Int64(options.rows)),
                ["ext_linegrid": true, "rgb": true],
            ])
            return version
        } catch let error as StartError {
            terminate()
            throw error
        } catch RPCError.connectionClosed {
            guard let process else { throw StartError.closedDuringStartup }
            // The connection closes when stdout ends, which can be before the
            // termination handler has the exit status, so wait for it.
            throw StartError.exitedDuringStartup(await process.waitForExit(timeout: .seconds(5)))
        } catch let error as RPCError {
            terminate()
            throw StartError.rpc(error)
        }
    }

    /// Tells this client when the server exits, and reads what it is.
    /// A VimLeave notification is sent before the channel closes, so a close
    /// after it is a normal exit and not a crash.
    static let attachLua = """
        local chan = ...
        local group = vim.api.nvim_create_augroup('neoplex.leave.' .. chan, {})
        vim.api.nvim_create_autocmd('VimLeave', {
          group = group,
          callback = function() pcall(vim.rpcnotify, chan, 'neoplex.leaving', vim.v.exiting or 0) end,
        })
        return {vim.fn.getpid(), vim.uv.os_gethostname(), vim.v.servername}
        """

    /// Ends this connection: stops an embedded child, or closes the socket
    /// (which leaves a socket server running).
    public func terminate() {
        if let process {
            process.terminate()
        } else {
            socket?.close()
        }
    }

    /// Sends keys with `nvim_input`. Never blocks.
    public func input(_ keys: String) {
        rpc.request("nvim_input", [.string(keys)]) { _ in }
    }

    /// Sends a mouse event with `nvim_input_mouse`, on grid 0 so nvim
    /// finds the window itself. Never blocks.
    public func inputMouse(_ event: MouseInput) {
        rpc.request("nvim_input_mouse", [
            .string(event.button.rawValue), .string(event.action.rawValue), .string(event.modifierString),
            .int(0), .int(Int64(event.row)), .int(Int64(event.col)),
        ]) { result in
            if case let .failure(error) = result { Self.logFailure("nvim_input_mouse", error) }
        }
    }

    /// Asks where nvim's windows are. `completion` runs on the receiving
    /// thread, with nil if the request failed.
    public func screenLayout(completion: @escaping @Sendable (ScreenLayout?) -> Void) {
        rpc.request("nvim_exec_lua", [.string(ScreenLayout.lua), .array([])]) { result in
            switch result {
            case let .success(value): completion(ScreenLayout(value))
            case let .failure(error):
                Self.logFailure("reading the window layout", error)
                completion(nil)
            }
        }
    }

    /// Runs a command that acts on "the current UI" (`:connect`, `:detach`).
    /// nvim's current UI is the one that attached or gained focus last,
    /// which may be another client, so claim it first. The command is typed
    /// with `<Cmd>`, so errors show in nvim like any typed command's.
    public func commandAsCurrentUI(_ command: String) {
        setFocus(true)
        input("<Cmd>" + command.replacingOccurrences(of: "<", with: "<lt>") + "<CR>")
    }

    /// Tells nvim whether this UI has focus (`FocusGained`, `FocusLost`).
    /// Gaining focus also makes it nvim's current UI.
    public func setFocus(_ focused: Bool) {
        rpc.request("nvim_ui_set_focus", [.bool(focused)]) { result in
            if case let .failure(error) = result { Self.logFailure("nvim_ui_set_focus", error) }
        }
    }

    /// Runs an Ex command, logging a failure.
    public func command(_ command: String) {
        rpc.request("nvim_command", [.string(command)]) { result in
            if case let .failure(error) = result { Self.logFailure(command, error) }
        }
    }

    /// Sets a global option, as `:set` would, so `OptionSet` autocommands
    /// and the UI's `option_set` follow.
    public func setOption(_ name: String, _ value: MsgPackValue) {
        rpc.request("nvim_set_option_value", [.string(name), value, .map([])]) { result in
            if case let .failure(error) = result { Self.logFailure("setting \(name)", error) }
        }
    }

    /// Shows an error in nvim's message area and adds it to `:messages`.
    public func echoError(_ message: String) {
        rpc.request("nvim_echo", [.array([.array([.string(message), .string("ErrorMsg")])]), .bool(true), .map([])]) { result in
            if case let .failure(error) = result { Self.logFailure("nvim_echo", error) }
        }
    }

    /// Asks nvim to resize the UI grid. nvim answers with `grid_resize`,
    /// possibly smaller if another UI attached to the same server is smaller.
    public func tryResize(columns: Int, rows: Int) {
        rpc.request("nvim_ui_try_resize", [.int(Int64(columns)), .int(Int64(rows))]) { result in
            if case let .failure(error) = result { Self.logFailure("nvim_ui_try_resize", error) }
        }
    }

    /// Opens files with `:drop`, which switches to a window already showing
    /// the file, or else edits it in the current window (split when that
    /// window has unsaved changes).
    public func open(paths: [String]) {
        guard !paths.isEmpty else { return }
        rpc.request("nvim_exec_lua", [.string(Self.openLua), .array(paths.map { .string($0) })]) { result in
            if case let .failure(error) = result { Self.logFailure("opening files", error) }
        }
    }

    static let openLua = """
        for _, path in ipairs({...}) do
          vim.cmd('drop ' .. vim.fn.fnameescape(path))
        end
        """

    /// Logs to stderr, except when nvim has gone away, which is reported elsewhere.
    private static func logFailure(_ what: String, _ error: RPCError) {
        if case .connectionClosed = error { return }
        FileHandle.standardError.write(Data("neoplex: \(what) failed: \(error)\n".utf8))
    }

    private func applyRedraw(_ events: [RedrawEvent]) {
        for event in events {
            switch event {
            // Lifecycle events come without a flush; pass them on at once.
            case let .restart(address, config):
                handler(.restart(address: address, chanConfig: config))
            case let .connect(address):
                handler(.connect(address: address))
            default:
                for batch in batcher.add([event]) { handler(.redraw(batch)) }
            }
        }
    }

    private func connectionClosed() {
        Task {
            let disconnect = await classifyClose()
            if ownsRecorder { recorder?.close() }
            queue.async { self.handler(.closed(disconnect)) }
        }
    }

    /// Works out why the channel closed: an exit, a detach or a crash.
    private func classifyClose() async -> Disconnect {
        let leaving = lock.withLock { leavingCode }
        if let process {
            // A detached child keeps running; give an exiting one time to finish.
            if let exit = await process.waitForExit(timeout: leaving == nil ? .milliseconds(300) : .seconds(5)) {
                return .exited(exit)
            }
            return leaving.map { .exited(NvimExit(reason: .exited, code: $0)) } ?? .detached
        }
        if let leaving { return .exited(NvimExit(reason: .exited, code: leaving)) }
        guard let info = serverInfo, info.isLocal else { return .lost }
        // A crashed server can take a moment to go away.
        for _ in 0 ..< 6 {
            if !Self.isAlive(pid: info.pid) { return .lost }
            try? await Task.sleep(for: .milliseconds(50))
        }
        return .detached
    }

    static func isAlive(pid: Int32) -> Bool {
        kill(pid, 0) == 0 || errno == EPERM
    }

    static let localHostname: String = {
        var buffer = [CChar](repeating: 0, count: 256)
        guard gethostname(&buffer, buffer.count) == 0 else { return "" }
        return String(decoding: buffer.prefix { $0 != 0 }.map { UInt8(bitPattern: $0) }, as: UTF8.self)
    }()

    /// Lets the transport's close callback reach the client made after it.
    private final class CloseRelay: @unchecked Sendable {
        private let lock = NSLock()
        private var fired = false
        private var _action: (@Sendable () -> Void)?

        var action: (@Sendable () -> Void)? {
            get { lock.withLock { _action } }
            set {
                let run = lock.withLock { () -> Bool in
                    _action = newValue
                    return fired
                }
                if run { newValue?() }
            }
        }

        func fire() {
            let action = lock.withLock { () -> (@Sendable () -> Void)? in
                fired = true
                return _action
            }
            action?()
        }
    }
}

func shellQuote(_ s: String) -> String {
    if s.allSatisfy({ $0.isLetter || $0.isNumber || "/._-+".contains($0) }) { return s }
    return "'" + s.replacingOccurrences(of: "'", with: "'\\''") + "'"
}
