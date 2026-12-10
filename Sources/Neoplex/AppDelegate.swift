import AppKit
import NeoplexCore
import NeoplexRender

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuItemValidation, NSMenuDelegate {
    private let arguments: AppArguments
    // One window for now; the Session-per-window shape is what matters (M13c adds more).
    private var session: Session?
    /// The Server menu in the menu bar; refilled each time it opens.
    private let serverMenu = NSMenu(title: "Server")
    /// The last list found, shown at once while a fresh one is fetched.
    private var knownServers: [KnownServer] = []
    /// Items of the Server menu above the server list.
    private static let fixedServerItems = 2

    init(arguments: AppArguments) {
        self.arguments = arguments
    }

    /// The session is made here, not at didFinishLaunching, because files a
    /// Finder launch opens arrive between the two.
    func applicationWillFinishLaunching(_ notification: Notification) {
        session = Session(arguments: arguments) { NSApp.terminate(nil) }
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.mainMenu = makeMainMenu()
        session?.start()
        NSApp.activate()
    }

    /// Files opened from Finder, the Dock or `open -a`.
    func application(_ application: NSApplication, open urls: [URL]) {
        let paths = urls.filter(\.isFileURL).map(\.path)
        guard !paths.isEmpty else { return }
        session?.open(paths: paths)
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }

    /// ⌘Q, logout and shutdown ask nvim to `:confirm qa`. The answer waits
    /// until nvim exits or the user cancels; cancelling the quit outright
    /// would also cancel a logout or shutdown.
    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        guard let session else { return .terminateNow }
        let quitNow = session.requestQuit { proceed in
            NSApp.reply(toApplicationShouldTerminate: proceed)
        }
        return quitNow ? .terminateNow : .terminateLater
    }

    func applicationWillTerminate(_ notification: Notification) {
        session?.terminate()
    }

    @objc private func setOptionAsMeta(_ sender: NSMenuItem) {
        guard let id = sender.representedObject as? String, let value = OptionAsMeta(rawValue: id) else { return }
        Preferences.optionAsMeta = value
    }

    /// View › Renderer: saved, and applied to the window at once. The check
    /// mark shows the backend in use, which is CoreText when Metal is unavailable.
    @objc private func setRenderer(_ sender: NSMenuItem) {
        guard let id = sender.representedObject as? String, let kind = RendererKind(rawValue: id) else { return }
        Preferences.renderer = kind
        session?.setRenderer(kind)
    }

    // MARK: Text size

    @objc private func makeTextBigger(_ sender: Any?) { session?.changeTextSize(.bigger) }
    @objc private func makeTextSmaller(_ sender: Any?) { session?.changeTextSize(.smaller) }
    @objc private func makeTextActualSize(_ sender: Any?) { session?.changeTextSize(.reset) }

    // MARK: Server switcher

    /// ⇧⌘O: the server list as a popup over the window.
    @objc private func showServerSwitcher(_ sender: Any?) {
        guard let session else { return }
        Task {
            let servers = await session.knownServers()
            knownServers = servers
            let menu = NSMenu()
            addServerItems(servers, to: menu)
            let (view, point) = session.popupAnchor
            menu.popUp(positioning: nil, at: point, in: view)
        }
    }

    @objc private func connectToServer(_ sender: NSMenuItem) {
        guard let address = sender.representedObject as? String else { return }
        session?.connect(to: address)
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        guard menu === serverMenu, let session else { return }
        fillServerMenu(searching: true)
        // Fill in the fresh list when it arrives, even while the menu is open.
        Task {
            knownServers = await session.knownServers()
            fillServerMenu()
        }
    }

    private func fillServerMenu(searching: Bool = false) {
        while serverMenu.items.count > Self.fixedServerItems { serverMenu.removeItem(at: Self.fixedServerItems) }
        if searching, knownServers.isEmpty {
            serverMenu.addItem(withTitle: "Looking for Servers…", action: nil, keyEquivalent: "").isEnabled = false
            return
        }
        addServerItems(knownServers, to: serverMenu)
    }

    /// One item per server, the current one checked, then the SSH hosts.
    private func addServerItems(_ servers: [KnownServer], to menu: NSMenu) {
        if servers.isEmpty {
            menu.addItem(withTitle: "No Servers Found", action: nil, keyEquivalent: "").isEnabled = false
            return
        }
        var addedSeparator = false
        for server in servers {
            if server.isSSH, !addedSeparator {
                menu.addItem(.separator())
                addedSeparator = true
            }
            let item = menu.addItem(withTitle: Self.title(server), action: #selector(connectToServer(_:)), keyEquivalent: "")
            item.target = self
            item.representedObject = server.address
            item.toolTip = server.address
            item.state = server.isCurrent ? .on : .off
        }
    }

    /// "nvim.1234.0 — 3 min ago (pid 1234)".
    private static func title(_ server: KnownServer) -> String {
        guard !server.isSSH else { return server.address }
        var parts = [server.name]
        if server.active > 0 {
            let date = Date(timeIntervalSince1970: Double(server.active) / 1_000_000_000)
            parts.append("— active " + RelativeDateTimeFormatter().localizedString(for: date, relativeTo: Date()))
        } else {
            parts.append("— no input yet")
        }
        if let pid = server.pid { parts.append("(pid \(pid))") }
        return parts.joined(separator: " ")
    }

    func validateMenuItem(_ menuItem: NSMenuItem) -> Bool {
        if menuItem.action == #selector(connectToServer(_:)) {
            return menuItem.state != .on
        }
        if menuItem.action == #selector(setRenderer(_:)) {
            menuItem.state = menuItem.representedObject as? String == session?.activeRendererKind.rawValue ? .on : .off
        }
        if menuItem.action == #selector(setOptionAsMeta(_:)) {
            menuItem.state = menuItem.representedObject as? String == Preferences.optionAsMeta.rawValue ? .on : .off
        }
        return true
    }

    /// Only the shortcuts the app keeps (open-questions.md #5); every other
    /// Cmd chord goes to nvim. M13a builds the real menu.
    private func makeMainMenu() -> NSMenu {
        let metaMenu = NSMenu()
        for (title, value) in [("Off", OptionAsMeta.none), ("Left Option", .left), ("Right Option", .right), ("Both", .both)] {
            let item = metaMenu.addItem(withTitle: title, action: #selector(setOptionAsMeta(_:)), keyEquivalent: "")
            item.representedObject = value.rawValue
            item.target = self
        }
        let metaItem = NSMenuItem(title: "Option Key as Meta", action: nil, keyEquivalent: "")
        metaItem.submenu = metaMenu

        let appMenu = NSMenu()
        appMenu.addItem(metaItem)
        appMenu.addItem(.separator())
        appMenu.addItem(withTitle: "Hide Neoplex", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h")
        let hideOthers = appMenu.addItem(withTitle: "Hide Others", action: #selector(NSApplication.hideOtherApplications(_:)), keyEquivalent: "h")
        hideOthers.keyEquivalentModifierMask = [.command, .option]
        appMenu.addItem(.separator())
        appMenu.addItem(withTitle: "Quit Neoplex", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        let appItem = NSMenuItem()
        appItem.submenu = appMenu

        let switcher = serverMenu.addItem(withTitle: "Switch Server…", action: #selector(showServerSwitcher(_:)), keyEquivalent: "O")
        switcher.keyEquivalentModifierMask = [.command, .shift]
        switcher.target = self
        serverMenu.addItem(.separator())
        serverMenu.delegate = self
        let serverItem = NSMenuItem()
        serverItem.submenu = serverMenu

        // Text size sets guifont in nvim (M5). ⌘= is a hidden twin of ⌘+,
        // which on US keyboards is typed without Shift.
        let viewMenu = NSMenu(title: "View")
        for (title, key, action, hidden) in [
            ("Bigger", "+", #selector(makeTextBigger(_:)), false),
            ("Bigger", "=", #selector(makeTextBigger(_:)), true),
            ("Smaller", "-", #selector(makeTextSmaller(_:)), false),
            ("Actual Size", "0", #selector(makeTextActualSize(_:)), false),
        ] {
            let item = viewMenu.addItem(withTitle: title, action: action, keyEquivalent: key)
            item.target = self
            item.isHidden = hidden
            item.allowsKeyEquivalentWhenHidden = hidden
        }
        viewMenu.addItem(.separator())
        let rendererMenu = NSMenu()
        for kind in RendererKind.allCases {
            let item = rendererMenu.addItem(withTitle: kind.title, action: #selector(setRenderer(_:)), keyEquivalent: "")
            item.representedObject = kind.rawValue
            item.target = self
        }
        let rendererItem = viewMenu.addItem(withTitle: "Renderer", action: nil, keyEquivalent: "")
        rendererItem.submenu = rendererMenu
        let viewItem = NSMenuItem()
        viewItem.submenu = viewMenu

        let windowMenu = NSMenu(title: "Window")
        windowMenu.addItem(withTitle: "Minimize", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
        windowMenu.addItem(withTitle: "Close", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        let windowItem = NSMenuItem()
        windowItem.submenu = windowMenu

        let menu = NSMenu()
        menu.addItem(appItem)
        menu.addItem(viewItem)
        menu.addItem(serverItem)
        menu.addItem(windowItem)
        NSApp.windowsMenu = windowMenu
        return menu
    }
}
