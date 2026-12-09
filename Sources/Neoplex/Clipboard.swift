import AppKit
import NeoplexCore

/// Answers the clipboard provider's requests (`ClipboardProvider`) with the
/// system pasteboard.
@MainActor
enum Clipboard {
    /// Remembers nvim's register type next to the text, so a linewise or
    /// blockwise yank pastes back the same way.
    private static let regtypeType = NSPasteboard.PasteboardType("dev.neoplex.regtype")

    static func handle(_ method: String, _ params: [MsgPackValue]) -> Result<MsgPackValue, RPCError> {
        switch method {
        case ClipboardProvider.setMethod:
            let lines = params.first?.arrayValue?.compactMap(\.stringValue) ?? []
            let regtype = params.dropFirst().first?.stringValue ?? "v"
            let pasteboard = NSPasteboard.general
            pasteboard.clearContents()
            pasteboard.setString(ClipboardProvider.text(lines: lines), forType: .string)
            pasteboard.setString(regtype, forType: regtypeType)
            return .success(.nil)

        case ClipboardProvider.getMethod:
            let pasteboard = NSPasteboard.general
            let text = pasteboard.string(forType: .string) ?? ""
            // Set only when the text came from nvim; otherwise nvim decides.
            let regtype = pasteboard.string(forType: regtypeType) ?? ""
            let lines = ClipboardProvider.lines(text: text)
            return .success(.array([.array(lines.map { .string($0) }), .string(regtype)]))

        default:
            return .failure(.remote(RPCError.errorObject("Unknown method: \(method)")))
        }
    }
}
