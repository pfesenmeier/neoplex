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

    public static let installLua = """
        if vim.g.clipboard ~= nil then return end
        local function gui_chan()
          for _, ui in ipairs(vim.api.nvim_list_uis()) do
            local ok, info = pcall(vim.api.nvim_get_chan_info, ui.chan)
            if ok and info.client and info.client.name == 'neoplex' then return ui.chan end
          end
        end
        local function copy(lines, regtype)
          local chan = gui_chan()
          if chan then
            vim.rpcrequest(chan, '\(setMethod)', lines, regtype)
          else
            local text = table.concat(lines, '\\n')
            vim.system({ 'pbcopy' }, { stdin = text }):wait()
          end
        end
        local function paste()
          local chan = gui_chan()
          if chan then return vim.rpcrequest(chan, '\(getMethod)') end
          local out = vim.system({ 'pbpaste' }, { text = true }):wait().stdout or ''
          return { vim.split(out, '\\n', { plain = true }), '' }
        end
        vim.g.clipboard = {
          name = 'neoplex',
          copy = { ['+'] = copy, ['*'] = copy },
          paste = { ['+'] = paste, ['*'] = paste },
          cache_enabled = 0,
        }
        """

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
