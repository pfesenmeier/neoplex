import Foundation

/// The Lua Neoplex runs in nvim, read from the files in `Sources/NeoplexCore/Lua`.
/// The Windows app embeds the same files, so both apps send the same code.
enum LuaScripts {
    /// The text of `Lua/<name>.lua`. A missing file is a packaging bug, so it traps.
    static func source(_ name: String) -> String {
        guard let url = bundle.url(forResource: name, withExtension: "lua", subdirectory: "Lua")
                ?? bundle.url(forResource: name, withExtension: "lua"),
              let text = try? String(contentsOf: url, encoding: .utf8)
        else { fatalError("Lua/\(name).lua is missing from \(bundle.bundlePath)") }
        return text
    }

    /// SwiftPM's resource bundle for this module. Neoplex.app keeps it in
    /// Contents/Resources (scripts/bundle.sh copies it there, where code signing
    /// allows it); `swift run` and the tests find it next to the executable.
    private static let bundle: Bundle = {
        if let url = Bundle.main.resourceURL?.appendingPathComponent("Neoplex_NeoplexCore.bundle"),
           let inApp = Bundle(url: url) {
            return inApp
        }
        return Bundle.module
    }()
}
