import AppKit
import NeoplexCore
import NeoplexRender

/// One window, its grid model and the nvim server behind it.
///
/// Redraw batches are applied to the model on the model queue. At each
/// flush a snapshot of the model is handed to the main thread for drawing;
/// if main hasn't taken the last one yet, the newer one replaces it.
///
/// The window outlives any one connection: `:restart` and `:connect` swap
/// the server inside `NvimSession`, and the last frame stays on screen
/// until the new server's first flush.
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
    /// The frame, card and header around the grid (M8).
    private let chrome: ChromeView
    /// nvim's default background, which the chrome takes its colors from.
    private var chromeBackground: NeoplexCore.RGBColor?
    private let statusLabel: NSTextField
    private var nvim: NvimSession?
    /// True from a successful attach until the session ends.
    private var running = false
    private var version: NvimVersion?
    private var terminating = false
    /// Set once an error is on screen. Redraws then leave the window alone,
    /// so the error stays visible.
    private var showingError = false
    private let onCleanExit: () -> Void
    /// Set while the app waits to hear whether a quit goes ahead: true once
    /// nvim exits, false when the user cancels it in nvim.
    private var quitAnswer: ((Bool) -> Void)?
    /// The grid size last asked of nvim, so each new size is sent once.
    private var requestedSize: (columns: Int, rows: Int)?
    /// Files opened from Finder before nvim was ready for them.
    private var pendingOpen: [String] = []

    /// The fonts the grid is drawn with, and the option values they came from.
    private var fonts: FontSet
    private var fontOptions = FontOptions(guifont: "", linespace: 0)
    /// The backend asked for, which font changes make again. The one in use
    /// is `activeRendererKind`: CoreText when Metal is unavailable.
    private var rendererKind: RendererKind
    /// The backend actually drawing the grid.
    var activeRendererKind: RendererKind { gridView.renderer is MetalRenderer ? .metal : .coreText }
    /// What ⌘+, ⌘− and ⌘0 have sent, and the size ⌘0 goes back to.
    private var textSize = TextSize(defaultSize: Double(FontSet.defaultSize))

    /// - Parameter onCleanExit: called when nvim exits normally (`:q`).
    init(arguments: AppArguments, onCleanExit: @escaping () -> Void) {
        self.arguments = arguments
        self.onCleanExit = onCleanExit

        fonts = FontSet(guifont: GuiFont(entries: []))
        rendererKind = arguments.renderer ?? Preferences.renderer
        gridView = GridView(renderer: rendererKind.make(fonts: fonts))
        let gridSize = gridView.size(columns: Self.initialColumns, rows: Self.initialRows)
        gridView.frame = NSRect(origin: .zero, size: gridSize)
        let size = ChromeView.contentSize(forGrid: gridSize)

        // Shown over the grid while starting and after an error.
        statusLabel = NSTextField(wrappingLabelWithString: "Starting nvim…")
        statusLabel.font = .monospacedSystemFont(ofSize: 13, weight: .regular)
        statusLabel.textColor = .white
        statusLabel.isSelectable = true
        statusLabel.translatesAutoresizingMaskIntoConstraints = false

        chrome = ChromeView(gridView: gridView)
        chrome.frame = NSRect(origin: .zero, size: size)
        let content = chrome
        content.addSubview(statusLabel)
        NSLayoutConstraint.activate([
            statusLabel.leadingAnchor.constraint(equalTo: content.leadingAnchor, constant: 20),
            statusLabel.trailingAnchor.constraint(equalTo: content.trailingAnchor, constant: -20),
            statusLabel.topAnchor.constraint(equalTo: content.topAnchor, constant: ChromeView.insets.top + 12),
        ])

        // No titlebar: the content fills the window and the traffic lights
        // sit in the chrome's header. The title still names the window in
        // the Window menu and Mission Control.
        window = NSWindow(
            contentRect: NSRect(origin: .zero, size: size),
            styleMask: [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView],
            backing: .buffered,
            defer: false)
        window.title = "Neoplex"
        chrome.title = "Neoplex"
        window.titleVisibility = .hidden
        window.titlebarAppearsTransparent = true
        window.contentView = content
        window.isReleasedWhenClosed = false
        // Any width goes: the padding around the grid takes up what is left
        // past the last whole cell, as in Rex.
        window.contentMinSize = ChromeView.contentSize(forGrid: gridView.size(columns: Self.minimumColumns, rows: Self.minimumRows))
        if !window.setFrameUsingName(Self.frameName) { window.center() }
        window.setFrameAutosaveName(Self.frameName)
        super.init()
        window.delegate = self
        window.initialFirstResponder = gridView
        gridView.onInput = { [weak self] keys in self?.send(keys) }
        gridView.onResize = { [weak self] columns, rows in self?.resize(columns: columns, rows: rows) }
        gridView.onMouse = { [weak self] event in self?.sendMouse(event) }
        gridView.onLayoutNeeded = { [weak self] completion in self?.fetchScreenLayout(completion) }
        chrome.onAppearanceChange = { [weak self] in self?.applyChrome() }
        applyChrome()
    }

    // MARK: Chrome

    /// Applies the window settings: appearance, Glass or Classic, tint,
    /// transparency and animation style. Called at start and whenever one
    /// of them, nvim's background or the system appearance changes.
    func applyChrome() {
        window.appearance = Preferences.colorScheme.appearance
        let dark = window.effectiveAppearance.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua
        let palette = ChromePalette(
            background: chromeBackground ?? (dark ? 0x1E1E1E : 0xFFFFFF), darkAppearance: dark,
            style: Preferences.interfaceStyle, tinted: Preferences.tintWithTheme)
        let opacity = CGFloat(Preferences.windowOpacity)
        let translucent = opacity < 1
        window.isOpaque = !translucent
        window.backgroundColor = translucent ? .clear : ChromeView.nsColor(palette.frame)
        chrome.apply(palette, opacity: opacity, blur: Preferences.windowBlur)
        gridView.backgroundAlpha = opacity
        gridView.animationStyle = Preferences.effectiveAnimationStyle
        if translucent { window.invalidateShadow() }
    }

    func windowDidResize(_ notification: Notification) { chrome.layoutChrome() }
    func windowDidEnterFullScreen(_ notification: Notification) { chrome.layoutChrome() }
    func windowDidExitFullScreen(_ notification: Notification) { chrome.layoutChrome() }

    func start() {
        window.makeKeyAndOrderFront(nil)
        window.makeFirstResponder(gridView)
        Task { await launch() }
    }

    /// Asks nvim to quit with `:confirm qa`, so unsaved buffers get a prompt.
    /// Returns true when there is no running nvim to ask and the app can
    /// quit now. Otherwise `answer`, when given, is called later with true
    /// once nvim has exited, or false if the user cancelled.
    /// A server this window didn't start (`--server`, `:connect`) is
    /// detached from instead, and keeps running.
    func requestQuit(answer: ((Bool) -> Void)? = nil) -> Bool {
        guard running, !terminating, let nvim, let client = nvim.current else { return true }
        if let answer { quitAnswer = answer }
        if nvim.ownsServer {
            send(client.quitKeys)
        } else {
            nvim.detach()
        }
        return false
    }

    /// The servers the switcher offers.
    func knownServers() async -> [KnownServer] {
        let current = nvim?.current
        let environment = self.environment ?? ProcessInfo.processInfo.environment
        return await ServerDiscovery.list(from: current, environment: environment)
    }

    /// Moves this window to another server, as `:connect <address>` would.
    func connect(to address: String) {
        guard let nvim else { return }
        if showingError { clearError() }
        nvim.connect(to: address)
    }

    /// The server this window is attached to, if any.
    var currentAddress: String? { nvim?.current?.address }

    /// Where a popup menu over the grid should appear: near the top left.
    var popupAnchor: (NSView, NSPoint) { (gridView, NSPoint(x: 8, y: gridView.bounds.height - 8)) }

    /// Opens files in nvim, for example from Finder or the Dock. Files that
    /// arrive before nvim is running are opened once it is.
    func open(paths: [String]) {
        if running, let client = nvim?.current {
            client.open(paths: paths)
        } else {
            pendingOpen += paths
        }
    }

    func windowDidBecomeKey(_ notification: Notification) {
        gridView.windowKeyChanged()
        chrome.windowKeyChanged()
        nvim?.setFocus(true)
    }

    func windowDidResignKey(_ notification: Notification) {
        gridView.windowKeyChanged()
        chrome.windowKeyChanged()
        nvim?.setFocus(false)
    }

    /// Asks nvim for a new grid size. The view keeps drawing the old grid,
    /// anchored top-left, until nvim's `grid_resize` arrives.
    private func resize(columns: Int, rows: Int) {
        guard running, !showingError, let nvim else { return }
        guard requestedSize?.columns != columns || requestedSize?.rows != rows else { return }
        requestedSize = (columns, rows)
        // Also remembered for the next attach after a restart or connect.
        nvim.tryResize(columns: columns, rows: rows)
    }

    /// ⌘W and the close button quit nvim the same way, instead of killing it.
    func windowShouldClose(_ sender: NSWindow) -> Bool {
        requestQuit()
    }

    /// Stops nvim when the app quits.
    func terminate() {
        terminating = true
        gridView.logFrameStats()
        nvim?.terminate()
    }

    /// The login-shell environment, once read.
    private var environment: [String: String]?

    private func launch() async {
        // The login shell can take a moment; keep it off the main thread.
        let environment = await Task.detached { LoginEnvironment.read() }.value
        self.environment = environment

        var options: NvimClient.Options
        if let server = arguments.server {
            options = NvimClient.Options(server: server)
            options.connectRetry = .seconds(2)
        } else {
            let executable: URL
            if let path = arguments.nvimPath {
                executable = URL(fileURLWithPath: path)
            } else if let found = NvimLocator.find(environment: environment) {
                executable = found
            } else {
                showError("Could not find nvim.\n\nSearched the login-shell PATH:\n\(environment["PATH"] ?? "(empty)")\n\nInstall Neovim \(NvimVersion.minimum) or newer, or pass --nvim <path>.")
                return
            }
            options = NvimClient.Options(executable: executable, environment: environment)
            // Files from Finder that arrived while the login shell ran are opened
            // like command-line files; later ones wait for the attach.
            options.files = arguments.files + pendingOpen
            pendingOpen = []
        }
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

        let nvim: NvimSession
        let logEvents = arguments.logEvents
        // Only touched on the model queue, where the session delivers events.
        let store = ModelStore()
        do {
            nvim = try NvimSession(options: options) { [weak self] event in
                Session.log(event, logEvents: logEvents)
                if case let .redraw(batch, fresh) = event {
                    // A new server redraws everything. Until this batch's flush
                    // the view keeps showing the old server's last frame.
                    if fresh { store.model = Model() }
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
        self.nvim = nvim
        nvim.setFocus(window.isKeyWindow)
        nvim.setRequestHandler { method, params, reply in
            // NSPasteboard belongs to the main thread. nvim waits for the
            // reply; main never waits on nvim, so this can't deadlock.
            DispatchQueue.main.async { reply(Clipboard.handle(method, params)) }
        }

        if let server = options.server {
            Log.info("attaching to \(server)")
        } else {
            Log.info("starting \(options.executable?.path ?? "nvim")")
        }
        if let url = options.recordURL { Log.info("recording to \(url.path)") }

        do {
            let version = try await nvim.start()
            self.version = version
            running = true
            Log.info("attached to nvim \(version) at \(nvim.current?.address ?? "?")")
            if version < NvimVersion.minimum {
                Log.info("warning: nvim \(version) is older than the supported \(NvimVersion.minimum)")
            }
            if arguments.compare {
                // Plain stdout, so it can be copied or piped.
                print("Compare with nvim's own TUI:\n  \(nvim.current?.compareCommand ?? "?")")
                fflush(stdout)
            }
            afterAttach()
        } catch {
            showError("\(error)")
        }
    }

    /// The window may have changed size, or files arrived, while attaching.
    private func afterAttach() {
        let size = gridView.fittingGridSize
        resize(columns: size.columns, rows: size.rows)
        if !pendingOpen.isEmpty, let client = nvim?.current {
            client.open(paths: pendingOpen)
            pendingOpen = []
        }
    }

    private nonisolated static func log(_ event: NvimSession.Event, logEvents: Bool) {
        switch event {
        case let .redraw(batch, _):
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
        case let .moving(move):
            Log.info("moving: \(move)")
        case let .attached(attachment):
            Log.info("attached to nvim \(attachment.version) at \(attachment.address ?? "?")")
        case let .attachFailed(failure):
            Log.info("\(failure)")
        case let .ended(disconnect):
            Log.info("\(disconnect)")
        }
    }

    private func present(_ snapshot: Model) {
        guard !showingError else { return }
        statusLabel.isHidden = true
        applyFontOptions(snapshot)
        // nvim sends an empty title, for example when 'title' is turned off.
        let title = snapshot.title.isEmpty ? "Neoplex" : snapshot.title
        if window.title != title {
            window.title = title
            chrome.title = title
        }
        if snapshot.defaultColors.background != chromeBackground {
            chromeBackground = snapshot.defaultColors.background
            applyChrome()
        }
        gridView.present(snapshot)
    }

    // MARK: Fonts

    private struct FontOptions: Equatable {
        var guifont: String
        var linespace: Int
    }

    /// Rebuilds the fonts when nvim's `guifont` or `linespace` changed, then
    /// asks nvim for the grid that fits the window at the new cell size.
    ///
    /// The window keeps its size; any sliver left past the last whole cell
    /// shows the default background. Trimming the window to whole cells
    /// instead would shrink it a little on every ⌘+ and ⌘−.
    private func applyFontOptions(_ snapshot: Model) {
        let options = FontOptions(guifont: snapshot.options["guifont"]?.stringValue ?? "", linespace: snapshot.linespace)
        guard options != fontOptions else { return }
        if options.guifont != fontOptions.guifont { textSize.guifontChanged(to: options.guifont) }
        fontOptions = options
        let guifont = GuiFont(parsing: options.guifont)

        fonts = FontSet(guifont: guifont, linespace: options.linespace)
        if fonts.noneFound {
            let names = fonts.missing.map { "\"\($0)\"" }.joined(separator: ", ")
            nvim?.current?.echoError("Neoplex: no installed font named \(names); using the default font")
        }
        Log.info("font \(CTFontCopyFullName(fonts.regular.font)) \(CTFontGetSize(fonts.regular.font))pt, cell \(fonts.cellSize)")
        gridView.renderer = rendererKind.make(fonts: fonts)
        window.contentMinSize = ChromeView.contentSize(forGrid: gridView.size(columns: Self.minimumColumns, rows: Self.minimumRows))
        let size = gridView.fittingGridSize
        resize(columns: size.columns, rows: size.rows)
    }

    /// Switches the backend that draws the grid, keeping the fonts.
    func setRenderer(_ kind: RendererKind) {
        rendererKind = kind
        // Compared with the backend in use, not the one asked for: after Metal
        // fell back to CoreText, picking CoreText only records the choice.
        guard kind != activeRendererKind else { return }
        gridView.renderer = kind.make(fonts: fonts)
        Log.info("renderer: \(activeRendererKind.title)")
    }

    /// ⌘+, ⌘− and ⌘0. These set `guifont` in nvim, which sends it back
    /// through `option_set`; the fonts change then, like any other change.
    func changeTextSize(_ change: TextSize.Change) {
        guard running, let client = nvim?.current,
              let value = textSize.value(for: change, current: fontOptions.guifont, inUse: fonts.guifont, noneFound: fonts.noneFound)
        else { return }
        client.setOption("guifont", .string(value))
    }

    private func handle(_ event: NvimSession.Event) {
        switch event {
        case .redraw:
            // Delivered through `present` instead.
            break
        case let .notification(method, _) where method == NvimClient.quitCancelledMethod:
            answerQuit(false)
        case .notification, .stderr, .moving:
            break
        case .attached:
            running = true
            afterAttach()
        case let .attachFailed(failure):
            running = false
            showAttachFailure(failure)
        case let .ended(disconnect):
            handleEnd(disconnect)
        }
    }

    private func send(_ keys: String) {
        guard running, !showingError else { return }
        nvim?.current?.input(keys)
    }

    private func sendMouse(_ event: MouseInput) {
        guard running, !showingError else { return }
        nvim?.current?.inputMouse(event)
    }

    private func fetchScreenLayout(_ completion: @escaping @MainActor (ScreenLayout?) -> Void) {
        guard running, !showingError, let client = nvim?.current else { return completion(nil) }
        client.screenLayout { layout in
            DispatchQueue.main.async { MainActor.assumeIsolated { completion(layout) } }
        }
    }

    private func handleEnd(_ disconnect: NvimClient.Disconnect) {
        running = false
        // The app is waiting on this exit to finish quitting; let it.
        if quitAnswer != nil { return answerQuit(true) }
        // A startup error already explains why nvim stopped; keep it.
        if showingError { return }
        if disconnect.isClean || terminating {
            // `:q` quits the app; `:detach` closes the window and leaves the server running.
            onCleanExit()
        } else {
            showError("\(Self.capitalized(disconnect.description)).\n\nThe session has ended. Close this window to quit.")
        }
    }

    /// Asks whether to go back to the previous server or close the window.
    private func showAttachFailure(_ failure: NvimSession.AttachFailure) {
        showError("\(failure).")
        let alert = NSAlert()
        alert.messageText = "Could not attach to \(failure.address)"
        alert.informativeText = failure.message
        if let previous = failure.previous {
            alert.addButton(withTitle: "Go Back")
            alert.informativeText += "\n\nThe previous server (\(previous)) is still running."
        }
        alert.addButton(withTitle: "Close Window")
        alert.beginSheetModal(for: window) { [weak self] response in
            guard let self else { return }
            if let previous = failure.previous, response == .alertFirstButtonReturn {
                self.connect(to: previous)
            } else {
                self.onCleanExit()
            }
        }
    }

    private static func capitalized(_ s: String) -> String {
        s.prefix(1).uppercased() + s.dropFirst()
    }

    /// Takes the error off the window, for a new attach.
    private func clearError() {
        showingError = false
        statusLabel.textColor = .white
        statusLabel.stringValue = "Attaching…"
        gridView.isHidden = false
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
