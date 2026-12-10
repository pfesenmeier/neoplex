import Foundation
import NeoplexRender

/// Command-line options for the app.
///
///     Neoplex [--server <addr>] [--record <file>] [--compare] [--log-events] [--nvim <path>] [--allow-old-nvim] [--renderer metal|coretext] [files...]
struct AppArguments {
    /// Write every byte to and from nvim to this file (see docs/testing.md).
    var recordURL: URL?
    /// Print the command that attaches nvim's TUI to the same session.
    var compare = false
    /// Print every redraw event, not just a line per flush.
    var logEvents = false
    /// Use this nvim instead of searching PATH.
    var nvimPath: String?
    /// Attach to an nvim older than the supported minimum anyway.
    var allowOldNvim = false
    /// Attach to a running server instead of starting nvim.
    var server: String?
    /// The backend for this run, instead of the saved setting.
    var renderer: RendererKind?
    var files: [String] = []

    static func parse(_ argv: [String]) throws -> AppArguments {
        var result = AppArguments()
        var args = argv.dropFirst()[...]
        var onlyFiles = false
        while let arg = args.popFirst() {
            if onlyFiles {
                result.files.append(arg)
                continue
            }
            switch arg {
            case "--":
                onlyFiles = true
            case "--record":
                guard let path = args.popFirst() else { throw UsageError("--record needs a file path") }
                result.recordURL = URL(fileURLWithPath: path)
            case "--compare":
                result.compare = true
            case "--log-events":
                result.logEvents = true
            case "--allow-old-nvim":
                result.allowOldNvim = true
            case "--server":
                guard let address = args.popFirst() else { throw UsageError("--server needs an address") }
                result.server = address
            case "--renderer":
                guard let name = args.popFirst() else { throw UsageError("--renderer needs metal or coretext") }
                guard let kind = RendererKind(rawValue: name.lowercased()) else {
                    throw UsageError("unknown renderer \(name); use metal or coretext")
                }
                result.renderer = kind
            case "--nvim":
                guard let path = args.popFirst() else { throw UsageError("--nvim needs a path") }
                result.nvimPath = path
            case _ where arg.hasPrefix("-psn_"):
                // Added by older macOS when launched from Finder.
                continue
            case _ where arg.hasPrefix("-NS") || arg.hasPrefix("-Apple"):
                // User-defaults overrides added by Xcode and macOS; they take a value.
                _ = args.popFirst()
            case _ where arg.hasPrefix("--"):
                throw UsageError("unknown option \(arg)")
            default:
                result.files.append(arg)
            }
        }
        if result.server != nil, !result.files.isEmpty {
            throw UsageError("files can't be given with --server; open them from nvim")
        }
        return result
    }

    struct UsageError: Error, CustomStringConvertible {
        var description: String
        init(_ message: String) { description = message }
    }

    static let usage = """
        usage: Neoplex [--server <addr>] [--record <file>] [--compare] [--log-events] [--nvim <path>] [--allow-old-nvim] [--renderer metal|coretext] [files...]

          --server <addr>  attach to a running nvim server (a socket path or host:port);
                           closing the window detaches and leaves it running
          --record <file>  record all bytes to and from nvim, for neoplex-replay
          --compare        print the command that attaches nvim's own TUI to this session
          --log-events     print every redraw event (default: one line per flush)
          --nvim <path>    nvim executable to use (default: first nvim on the login-shell PATH)
          --allow-old-nvim attach to an nvim older than the supported minimum, for development
          --renderer <r>   draw with metal or coretext for this run (default: the View › Renderer setting)
        """
}
