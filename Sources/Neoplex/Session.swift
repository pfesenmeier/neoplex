import AppKit
import NeoplexCore
import NeoplexRender

/// One window, its grid model and the nvim process behind it.
///
/// Redraw batches are applied to the model on the model queue. At each
/// flush a snapshot of the model is handed to the main thread for drawing;
/// if main hasn't taken the last one yet, the newer one replaces it.
@MainActor
final class Session: NSObject, NSWindowDelegate {
    /// The window's size on first launch. After that it keeps the size and
    /// position it was last closed with.
    static let initialColumns = 80
    static let initialRows = 24
    /// The smallest window, in cells.
    static let minimumColumns = 20
    static let minimumRows = 4
    private static let frameName = "Neoplex"

    private let arguments: AppArguments
    private let window: NSWindow
    private let gridView: GridView
    private let statusLabel: NSTextField
    private var client: NvimClient?
    /// True from a successful attach until nvim exits.
    private var running = false
    private var version: NvimVersion?
    private var terminating = false
    /// Set once an error is on screen. Redraws then leave the window alone,
    /// so the error stays visible.
    private var showingError = false
    /// True while `client.start()` is running. An exit that arrives then is
    /// held, because the startup error explains it better.
    private var starting = false
    private var exitDuringStartup: NvimExit?
    private let onCleanExit: () -> Void
    /// Set while the app waits to hear whether a quit goes ahead: true once
    /// nvim exits, false when the user cancels it in nvim.
    private var quitAnswer: ((Bool) -> Void)?
    /// The grid size last asked of nvim, so each new size is sent once.
    private var requestedSize: (columns: Int, rows: Int)?
    /// Files opened from Finder before nvim was ready for them.
    private var pendingOpen: [String] = []

    /// - Parameter onCleanExit: called when nvim exits normally (`:q`).
    init(arguments: AppArguments, onCleanExit: @escaping () -> Void) {
        self.arguments = arguments
        self.onCleanExit = onCleanExit

        gridView = GridView(renderer: CoreTextRenderer())
        let size = gridView.size(columns: Self.initialColumns, rows: Self.initialRows)
        gridView.frame = NSRect(origin: .zero, size: size)
        gridView.autoresizingMask = [.width, .height]

        // Shown over the grid while starting and after an error.
        statusLabel = NSTextField(wrappingLabelWithString: "Starting nvim…")
        statusLabel.font = .monospacedSystemFont(ofSize: 13, weight: .regular)
        statusLabel.textColor = .white
        statusLabel.isSelectable = true
        statusLabel.translatesAutoresizingMaskIntoConstraints = false

        let content = NSView(frame: gridView.frame)
        content.addSubview(gridView)
        content.addSubview(statusLabel)
        NSLayoutConstraint.activate([
            statusLabel.leadingAnchor.constraint(equalTo: content.leadingAnchor, constant: 20),
            statusLabel.trailingAnchor.constraint(equalTo: content.trailingAnchor, constant: -20),
            statusLabel.topAnchor.constraint(equalTo: content.topAnchor, constant: 20),
        ])

        window = NSWindow(
            contentRect: NSRect(origin: .zero, size: size),
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false)
        window.title = "Neoplex"
        window.contentView = content
        window.isReleasedWhenClosed = false
        // Drag in whole cells, so no sliver of background is left at the edges.
        window.contentResizeIncrements = gridView.renderer.cellSize
        window.contentMinSize = gridView.size(columns: Self.minimumColumns, rows: Self.minimumRows)
        if !window.setFrameUsingName(Self.frameName) { window.center() }
        window.setFrameAutosaveName(Self.frameName)
        super.init()
        window.delegate = self
        window.initialFirstResponder = gridView
        gridView.onInput = { [weak self] keys in self?.send(keys) }
        gridView.onResize = { [weak self] columns, rows in self?.resize(columns: columns, rows: rows) }
    }

    func start() {
        window.makeKeyAndOrderFront(nil)
        window.makeFirstResponder(gridView)
        Task { await launch() }
    }

    /// Asks nvim to quit with `:confirm qa`, so unsaved buffers get a prompt.
    /// Returns true when there is no running nvim to ask and the app can
    /// quit now. Otherwise `answer`, when given, is called later with true
    /// once nvim has exited, or false if the user cancelled.
    func requestQuit(answer: ((Bool) -> Void)? = nil) -> Bool {
        guard running, !terminating, let client else { return true }
        if let answer { quitAnswer = answer }
        send(client.quitKeys)
        return false
    }

    /// Opens files in nvim, for example from Finder or the Dock. Files that
    /// arrive before nvim is running are opened once it is.
    func open(paths: [String]) {
        if running, let client {
            client.open(paths: paths)
        } else {
            pendingOpen += paths
        }
    }

    func windowDidBecomeKey(_ notification: Notification) { gridView.windowKeyChanged() }
    func windowDidResignKey(_ notification: Notification) { gridView.windowKeyChanged() }

    /// Asks nvim for a new grid size. The view keeps drawing the old grid,
    /// anchored top-left, until nvim's `grid_resize` arrives.
    private func resize(columns: Int, rows: Int) {
        guard running, !showingError, let client else { return }
        guard requestedSize?.columns != columns || requestedSize?.rows != rows else { return }
        requestedSize = (columns, rows)
        client.tryResize(columns: columns, rows: rows)
    }

    /// ⌘W and the close button quit nvim the same way, instead of killing it.
    func windowShouldClose(_ sender: NSWindow) -> Bool {
        requestQuit()
    }

    /// Stops nvim when the app quits.
    func terminate() {
        terminating = true
        gridView.logFrameStats()
        client?.terminate()
    }

    private func launch() async {
        // The login shell can take a moment; keep it off the main thread.
        let environment = await Task.detached { LoginEnvironment.read() }.value

        let executable: URL
        if let path = arguments.nvimPath {
            executable = URL(fileURLWithPath: path)
        } else if let found = NvimLocator.find(environment: environment) {
            executable = found
        } else {
            showError("Could not find nvim.\n\nSearched the login-shell PATH:\n\(environment["PATH"] ?? "(empty)")\n\nInstall Neovim \(NvimVersion.minimum) or newer, or pass --nvim <path>.")
            return
        }

        var options = NvimClient.Options(executable: executable, environment: environment)
        // Files from Finder that arrived while the login shell ran are opened
        // like command-line files; later ones wait for the attach.
        options.files = arguments.files + pendingOpen
        pendingOpen = []
        options.recordURL = arguments.recordURL
        options.allowOlderNvim = arguments.allowOldNvim
        options.installClipboard = true
        let size = gridView.fittingGridSize
        options.columns = size.columns
        options.rows = size.rows
        requestedSize = size
        let cwd = FileManager.default.currentDirectoryPath
        // Finder launches start in "/", which is never what you want to edit.
        options.workingDirectory = URL(fileURLWithPath: cwd == "/" ? NSHomeDirectory() : cwd)

        let client: NvimClient
        let logEvents = arguments.logEvents
        // Only touched on the model queue, where the client delivers events.
        let store = ModelStore()
        do {
            client = try NvimClient(options: options) { [weak self] event in
                Session.log(event, logEvents: logEvents)
                if case let .redraw(batch) = event {
                    store.model.apply(batch)
                    // Only the newest snapshot gets drawn, so one waiting is enough.
                    guard store.offer(store.model) else { return }
                    DispatchQueue.main.async {
                        MainActor.assumeIsolated {
                            if let snapshot = store.take() { self?.present(snapshot) }
                        }
                    }
                    return
                }
                // DispatchQueue.main keeps events in order; a Task per event would not.
                DispatchQueue.main.async {
                    MainActor.assumeIsolated { self?.handle(event) }
                }
            }
        } catch {
            showError("Could not start recording: \(error)")
            return
        }
        self.client = client
        client.setRequestHandler { method, params, reply in
            // NSPasteboard belongs to the main thread. nvim waits for the
            // reply; main never waits on nvim, so this can't deadlock.
            DispatchQueue.main.async { reply(Clipboard.handle(method, params)) }
        }

        Log.info("starting \(executable.path) (socket \(options.socketPath))")
        if let url = options.recordURL { Log.info("recording to \(url.path)") }

        starting = true
        defer { starting = false }
        do {
            let version = try await client.start()
            self.version = version
            running = true
            Log.info("attached to nvim \(version)")
            if version < NvimVersion.minimum {
                Log.info("warning: nvim \(version) is older than the supported \(NvimVersion.minimum)")
            }
            if arguments.compare {
                // Plain stdout, so it can be copied or piped.
                print("Compare with nvim's own TUI:\n  \(client.compareCommand)")
                fflush(stdout)
            }
            if let exit = exitDuringStartup { return handleExit(exit) }
            // The window may have changed size, or files arrived, during startup.
            let size = gridView.fittingGridSize
            resize(columns: size.columns, rows: size.rows)
            if !pendingOpen.isEmpty {
                client.open(paths: pendingOpen)
                pendingOpen = []
            }
        } catch {
            showError("\(error)")
        }
    }

    private nonisolated static func log(_ event: NvimClient.Event, logEvents: Bool) {
        switch event {
        case let .redraw(batch):
            if logEvents {
                for e in batch { Log.event(e.summary) }
            } else {
                var counts: [String: Int] = [:]
                for e in batch { counts[e.name, default: 0] += 1 }
                let parts = counts.sorted { $0.value > $1.value }.map { "\($0.key)×\($0.value)" }
                Log.event("flush: \(batch.count) events (\(parts.joined(separator: ", ")))")
            }
        case let .notification(method, params):
            Log.info("notification \(method) \(MsgPackValue.array(params))")
        case let .stderr(line):
            Log.info("nvim stderr: \(line)")
        case let .exited(exit):
            Log.info("nvim \(exit)")
        }
    }

    private func present(_ snapshot: Model) {
        guard !showingError else { return }
        statusLabel.isHidden = true
        // nvim sends an empty title, for example when 'title' is turned off.
        let title = snapshot.title.isEmpty ? "Neoplex" : snapshot.title
        if window.title != title { window.title = title }
        gridView.present(snapshot)
    }

    private func handle(_ event: NvimClient.Event) {
        switch event {
        case .redraw:
            // Delivered through `present` instead.
            break
        case let .notification(method, _) where method == NvimClient.quitCancelledMethod:
            answerQuit(false)
        case .notification, .stderr:
            break
        case let .exited(exit):
            if starting {
                exitDuringStartup = exit
            } else {
                handleExit(exit)
            }
        }
    }

    private func send(_ keys: String) {
        guard running, !showingError else { return }
        client?.input(keys)
    }

    private func handleExit(_ exit: NvimExit) {
        running = false
        // The app is waiting on this exit to finish quitting; let it.
        if quitAnswer != nil { return answerQuit(true) }
        // A startup error already explains why nvim stopped; keep it.
        if showingError { return }
        if exit.isClean || terminating {
            onCleanExit()
        } else {
            showError("nvim \(exit).\n\nThe session has ended. Close this window to quit.")
        }
    }

    private func answerQuit(_ proceed: Bool) {
        let answer = quitAnswer
        quitAnswer = nil
        answer?(proceed)
    }

    private func showError(_ message: String) {
        Log.error(message.replacingOccurrences(of: "\n\n", with: " "))
        showingError = true
        statusLabel.textColor = .systemRed
        statusLabel.stringValue = message
        statusLabel.isHidden = false
        // Draw the error on the window background, not over the last frame.
        gridView.isHidden = true
        window.makeKeyAndOrderFront(nil)
    }
}

/// The model a session's events are applied to, and the snapshot waiting
/// for the main thread.
///
/// `model` is only touched on the client's model queue and `pending` only
/// under `lock`, which is what makes the unchecked Sendable safe.
private final class ModelStore: @unchecked Sendable {
    var model = Model()
    private let lock = NSLock()
    private var pending: Model?

    /// Stores the newest snapshot. Returns true when none was waiting, so
    /// the caller has to schedule the main-thread hop that takes it.
    func offer(_ snapshot: Model) -> Bool {
        lock.withLock {
            defer { pending = snapshot }
            return pending == nil
        }
    }

    /// Takes the waiting snapshot, leaving none.
    func take() -> Model? {
        lock.withLock {
            defer { pending = nil }
            return pending
        }
    }
}
