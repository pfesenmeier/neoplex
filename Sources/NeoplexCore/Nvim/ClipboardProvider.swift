/// The `g:clipboard` provider that routes `"+` and `"*` to the GUI.
///
/// nvim calls the GUI with `neoplex.clipboard_set` and `neoplex.clipboard_get`
/// requests. It finds the GUI's channel each time, by client name, so the
/// provider keeps working when the channel changes. With no Neoplex UI
/// attached (after `:detach`) it falls back to pbcopy and pbpaste.
///
/// It is installed before `nvim_ui_attach`, which is before an embedded nvim
/// reads the user's config, so a config that sets `g:clipboard` wins.
public enum ClipboardProvider {
    public static let setMethod = "neoplex.clipboard_set"
    public static let getMethod = "neoplex.clipboard_get"

    /// Takes the two method names as arguments.
    public static let installLua = LuaScripts.source("clipboard")

    /// The text to put on the system clipboard. nvim already ends a linewise
    /// register with an empty line, so the text ends with a newline.
    public static func text(lines: [String]) -> String {
        lines.joined(separator: "\n")
    }

    /// The lines of clipboard text. nvim drops the empty last line itself
    /// when the register is linewise; with an empty regtype it decides the
    /// type, and text ending in a newline pastes linewise.
    public static func lines(text: String) -> [String] {
        text.components(separatedBy: "\n")
    }
}
