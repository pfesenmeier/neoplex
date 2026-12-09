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

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.mainMenu = makeMainMenu()
        let session = Session(arguments: arguments) { NSApp.terminate(nil) }
        self.session = session
        session.start()
        NSApp.activate()
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }

    /// ⌘Q asks nvim to `:confirm qa`; the app quits once nvim exits.
    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        session?.requestQuit() ?? true ? .terminateNow : .terminateCancel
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
