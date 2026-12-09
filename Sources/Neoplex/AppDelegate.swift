import AppKit

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    private let arguments: AppArguments
    // One window for now; the Session-per-window shape is what matters (M13c adds more).
    private var session: Session?

    init(arguments: AppArguments) {
        self.arguments = arguments
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.mainMenu = Self.makeMainMenu()
        let session = Session(arguments: arguments) { NSApp.terminate(nil) }
        self.session = session
        session.start()
        NSApp.activate()
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }

    func applicationWillTerminate(_ notification: Notification) {
        session?.terminate()
    }

    /// Just enough menu for ⌘Q and ⌘H to work. M13a builds the real one.
    private static func makeMainMenu() -> NSMenu {
        let appMenu = NSMenu()
        appMenu.addItem(withTitle: "Hide Neoplex", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h")
        appMenu.addItem(.separator())
        appMenu.addItem(withTitle: "Quit Neoplex", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        let appItem = NSMenuItem()
        appItem.submenu = appMenu
        let menu = NSMenu()
        menu.addItem(appItem)
        return menu
    }
}
