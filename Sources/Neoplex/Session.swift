import AppKit
import NeoplexCore

/// One window and the nvim process behind it.
///
/// Nothing is rendered yet (that is M2). The window shows the connection
/// state, and redraw events are logged to stdout.
@MainActor
final class Session {
    private let arguments: AppArguments
    private let window: NSWindow
    private let statusLabel: NSTextField
    private var client: NvimClient?
    private var version: NvimVersion?
    private var flushCount = 0
    private var terminating = false
    private let onCleanExit: () -> Void

    /// - Parameter onCleanExit: called when nvim exits normally (`:q`).
    init(arguments: AppArguments, onCleanExit: @escaping () -> Void) {
        self.arguments = arguments
        self.onCleanExit = onCleanExit

        statusLabel = NSTextField(wrappingLabelWithString: "Starting nvim…")
        statusLabel.font = .monospacedSystemFont(ofSize: 13, weight: .regular)
        statusLabel.isSelectable = true
        statusLabel.translatesAutoresizingMaskIntoConstraints = false

        let content = NSView()
        content.addSubview(statusLabel)
        NSLayoutConstraint.activate([
            statusLabel.leadingAnchor.constraint(equalTo: content.leadingAnchor, constant: 20),
            statusLabel.trailingAnchor.constraint(equalTo: content.trailingAnchor, constant: -20),
            statusLabel.topAnchor.constraint(equalTo: content.topAnchor, constant: 20),
        ])

        window = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 720, height: 420),
            styleMask: [.titled, .closable, .miniaturizable],
            backing: .buffered,
            defer: false)
        window.title = "Neoplex"
        window.contentView = content
        window.isReleasedWhenClosed = false
        window.center()
    }

    func start() {
        window.makeKeyAndOrderFront(nil)
        Task { await launch() }
    }

    /// Stops nvim when the app quits. M13b replaces this with `:confirm qa`.
    func terminate() {
        terminating = true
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
        options.files = arguments.files
        options.recordURL = arguments.recordURL
        options.allowOlderNvim = arguments.allowOldNvim
        let cwd = FileManager.default.currentDirectoryPath
        // Finder launches start in "/", which is never what you want to edit.
        options.workingDirectory = URL(fileURLWithPath: cwd == "/" ? NSHomeDirectory() : cwd)

        let client: NvimClient
        do {
            client = try NvimClient(options: options) { [weak self] event in
                // Logging happens on the model queue; UI updates hop to main.
                Session.log(event, logEvents: self?.arguments.logEvents ?? false)
                Task { @MainActor in self?.handle(event) }
            }
        } catch {
            showError("Could not start recording: \(error)")
            return
        }
        self.client = client

        Log.info("starting \(executable.path) (socket \(options.socketPath))")
        if let url = options.recordURL { Log.info("recording to \(url.path)") }

        do {
            let version = try await client.start()
            self.version = version
            Log.info("attached to nvim \(version)")
            if version < NvimVersion.minimum {
                Log.info("warning: nvim \(version) is older than the supported \(NvimVersion.minimum)")
            }
            if arguments.compare {
                // Plain stdout, so it can be copied or piped.
                print("Compare with nvim's own TUI:\n  \(client.compareCommand)")
                fflush(stdout)
            }
            updateStatus()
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

    private func handle(_ event: NvimClient.Event) {
        switch event {
        case let .redraw(batch):
            flushCount += 1
            for case let .setTitle(title) in batch where !title.isEmpty { window.title = title }
            updateStatus()
        case .notification, .stderr:
            break
        case let .exited(exit):
            if exit.isClean || terminating {
                onCleanExit()
            } else {
                showError("nvim \(exit).\n\nThe session has ended. Close this window to quit.")
            }
        }
    }

    private func updateStatus() {
        guard let client else { return }
        statusLabel.textColor = .labelColor
        statusLabel.stringValue = """
            Attached to nvim \(version.map(String.init(describing:)) ?? "?") (pid \(client.process.processIdentifier))
            Redraw batches received: \(flushCount)

            Nothing is drawn yet: the grid arrives in M2.
            Drive this session from a terminal with:

              \(client.compareCommand)
            """
    }

    private func showError(_ message: String) {
        Log.error(message.replacingOccurrences(of: "\n\n", with: " "))
        statusLabel.textColor = .systemRed
        statusLabel.stringValue = message
        window.makeKeyAndOrderFront(nil)
    }
}
