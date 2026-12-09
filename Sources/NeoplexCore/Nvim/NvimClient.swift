import Foundation

/// Runs one embedded nvim and turns its output into typed redraw batches.
///
/// This is the platform-independent half of a window's Session: process,
/// rpc, startup handshake and event batching. Events are delivered in order
/// on a private serial queue (the "model queue" in docs/architecture.md).
public final class NvimClient: @unchecked Sendable {
    public struct Options: Sendable {
        public var executable: URL
        /// Files to open, passed after `--`.
        public var files: [String] = []
        public var environment: [String: String]
        public var workingDirectory: URL?
        public var socketPath: String = NvimClient.makeSocketPath()
        public var recordURL: URL?
        public var columns = 80
        public var rows = 24
        /// Extra arguments for nvim, before the file list (tests use `--clean`).
        public var extraArguments: [String] = []
        /// Attach to an nvim older than `NvimVersion.minimum` anyway, for development.
        public var allowOlderNvim = false
        /// Install `ClipboardProvider` before attaching. The client must then
        /// answer its requests (see `setRequestHandler`).
        public var installClipboard = false

        public init(executable: URL, environment: [String: String]) {
            self.executable = executable
            self.environment = environment
        }
    }

    public enum Event: Sendable {
        /// One complete redraw batch, ending with `.flush`.
        case redraw([RedrawEvent])
        /// Any notification other than `redraw`.
        case notification(method: String, params: [MsgPackValue])
        /// A line nvim wrote to stderr.
        case stderr(String)
        /// The process ended. Always the last event.
        case exited(NvimExit)
    }

    public enum StartError: Error, CustomStringConvertible {
        case tooOld(found: NvimVersion, required: NvimVersion)
        case unreadableAPIInfo
        case exitedDuringStartup(NvimExit?)
        case rpc(RPCError)

        public var description: String {
            switch self {
            case let .tooOld(found, required): return "nvim \(found) is too old; Neoplex needs \(required) or newer"
            case .unreadableAPIInfo: return "could not read the nvim version from nvim_get_api_info"
            case let .exitedDuringStartup(exit): return "nvim exited during startup" + (exit.map { " (\($0))" } ?? "")
            case let .rpc(error): return "nvim did not start: \(error)"
            }
        }
    }

    public let options: Options
    public let process: NvimProcess
    public var rpc: RPCConnection { process.rpc }

    private let queue = DispatchQueue(label: "neoplex.nvim.model")
    private let handler: @Sendable (Event) -> Void
    private let recorder: RecordingWriter?

    // Only touched on `queue`.
    private var batcher = RedrawBatcher()

    private let channelLock = NSLock()
    private var _channelID: Int64?
    /// This client's channel in nvim, known once `start()` has read the api info.
    public var channelID: Int64? { channelLock.withLock { _channelID } }

    /// - Parameter handler: receives every event, in order, on the model queue.
    public init(options: Options, handler: @escaping @Sendable (Event) -> Void) throws {
        self.options = options
        self.handler = handler
        recorder = try options.recordURL.map { try RecordingWriter(url: $0) }

        let queue = queue
        let socketPath = options.socketPath
        let arguments = ["--embed", "--listen", socketPath] + options.extraArguments
            + (options.files.isEmpty ? [] : ["--"] + options.files)
        process = NvimProcess(
            executable: options.executable,
            arguments: arguments,
            environment: options.environment,
            workingDirectory: options.workingDirectory,
            recorder: recorder,
            onStderr: { line in queue.async { handler(.stderr(line)) } },
            onExit: { [recorder] exit in
                recorder?.close()
                try? FileManager.default.removeItem(atPath: socketPath)
                queue.async { handler(.exited(exit)) }
            })

        process.rpc.setNotificationHandler { [weak self] method, params in
            guard let self else { return }
            // Decode on the read thread; apply in order on the model queue.
            if method == "redraw" {
                let events = RedrawEvent.decode(redrawParams: params)
                queue.async { self.applyRedraw(events) }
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
        "nvim --server \(shellQuote(options.socketPath)) --remote-ui"
    }

    /// Spawns nvim, checks its version and attaches as a UI.
    /// Returns the version once `nvim_ui_attach` has succeeded.
    @discardableResult
    public func start() async throws -> NvimVersion {
        try process.start()
        do {
            rpc.notify("nvim_set_client_info", [
                "neoplex",
                ["major": 0, "minor": 1, "patch": 0],
                "ui",
                [:],
                [:],
            ])
            let apiInfo = try await rpc.request("nvim_get_api_info")
            guard let version = NvimVersion(apiInfo: apiInfo) else { throw StartError.unreadableAPIInfo }
            channelLock.withLock { _channelID = apiInfo[0]?.int64Value }
            guard version >= NvimVersion.minimum || options.allowOlderNvim else {
                throw StartError.tooOld(found: version, required: NvimVersion.minimum)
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
            process.terminate()
            throw error
        } catch RPCError.connectionClosed {
            // The connection closes when stdout ends, which can be before the
            // termination handler has the exit status, so wait for it.
            throw StartError.exitedDuringStartup(await process.waitForExit())
        } catch let error as RPCError {
            process.terminate()
            throw StartError.rpc(error)
        }
    }

    public func terminate() { process.terminate() }

    /// Sends keys with `nvim_input`. Never blocks.
    public func input(_ keys: String) {
        rpc.request("nvim_input", [.string(keys)]) { _ in }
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
        for batch in batcher.add(events) { handler(.redraw(batch)) }
    }

    /// A socket path short enough for `sun_path` (104 bytes on macOS).
    public static func makeSocketPath() -> String {
        let name = "neoplex-\(ProcessInfo.processInfo.processIdentifier)-\(UUID().uuidString.prefix(8)).sock"
        let tmp = NSTemporaryDirectory()
        let candidate = (tmp as NSString).appendingPathComponent(name)
        return candidate.utf8.count < 100 ? candidate : "/tmp/" + name
    }
}

func shellQuote(_ s: String) -> String {
    if s.allSatisfy({ $0.isLetter || $0.isNumber || "/._-+".contains($0) }) { return s }
    return "'" + s.replacingOccurrences(of: "'", with: "'\\''") + "'"
}
