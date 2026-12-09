import AppKit
import NeoplexCore

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuItemValidation {
    private let arguments: AppArguments
    // One window for now; the Session-per-window shape is what matters (M13c adds more).
    private var session: Session?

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

    func validateMenuItem(_ menuItem: NSMenuItem) -> Bool {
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

        let windowMenu = NSMenu(title: "Window")
        windowMenu.addItem(withTitle: "Minimize", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
        windowMenu.addItem(withTitle: "Close", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        let windowItem = NSMenuItem()
        windowItem.submenu = windowMenu

        let menu = NSMenu()
        menu.addItem(appItem)
        menu.addItem(windowItem)
        NSApp.windowsMenu = windowMenu
        return menu
    }
}
