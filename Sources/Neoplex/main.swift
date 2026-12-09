import AppKit

let arguments: AppArguments
do {
    arguments = try AppArguments.parse(CommandLine.arguments)
} catch {
    FileHandle.standardError.write(Data("neoplex: \(error)\n\n\(AppArguments.usage)\n".utf8))
    exit(2)
}

// Without this AppKit also opens the file arguments as documents, so they
// would reach `application(_:open:)` on top of being passed to nvim.
UserDefaults.standard.register(defaults: ["NSTreatUnknownArgumentsAsOpen": "NO"])

let app = NSApplication.shared
let delegate = AppDelegate(arguments: arguments)
app.delegate = delegate
// Needed when running as a bare executable rather than from an .app bundle.
app.setActivationPolicy(.regular)
app.run()
