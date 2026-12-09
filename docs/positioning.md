# Positioning: Neoplex versus Neovim in a terminal

The competition isn't other Neovim GUIs. It's **Neovim inside a good
terminal**: Ghostty, or Rex (whose pane chrome we copy, see
[design/rex.md](design/rex.md)). Those setups are fast, native-looking and
already installed. Neoplex has to be better at things a terminal *can't*
do, not slightly better at things it already does well.

This doc says where that line is, and what that means for the roadmap.

## Where the limits come from

Most TUI limits come from the terminal. It is a character grid fed by
escape codes, and a terminal emulator sits between Neovim and the pixels.
A GUI attaches to Neovim's UI protocol directly and renders the pixels
itself. Some limits stay with a GUI too, because Neovim itself thinks in a
grid.

So the differentiation is everything between "terminal grid" and "Neovim
grid". Everything above Neovim's grid stays out of reach for both.

## The comparison

Ghostty is a strong terminal: it supports the kitty keyboard protocol,
the kitty graphics protocol, truecolor, styled underlines, OSC 52 and
grapheme-aware widths. So several classic TUI gaps are already closed
*there*. The table is honest about that. "Ghostty" is the best case for a
terminal; Rex and others may be worse.

| Area | Neovim in Ghostty / Rex | Neoplex | Edge | Milestone |
|------|-------------------------|---------|------|-----------|
| Ambiguous keys (`<C-i>`/`<Tab>`, `<C-m>`/`<CR>`, `<C-[>`/`<Esc>`), Ctrl+Shift chords | Fixed only with the kitty keyboard protocol, which Ghostty has. Breaks again inside tmux or an old SSH hop. | Always distinct: `keyDown` goes straight to `nvim_input` | Small vs Ghostty, large vs tmux | M3 |
| Cmd key | The terminal keeps most ⌘ chords for itself; the rest need the kitty protocol | Every ⌘ chord except a short fixed list reaches nvim as `<D-…>` | **Neoplex** | M3 |
| Esc delay | `ttimeoutlen` tuning; still a delay through tmux | None: there is no escape-sequence parsing | **Neoplex** | M3 |
| IME | Terminal-dependent, composition often drawn by the terminal off-grid | `NSTextInputClient`, marked text drawn at the cursor | **Neoplex** | M3, M4 |
| Scrolling | One cell at a time | Pixel-smooth per window (`win_viewport`) | **Neoplex** | M9b |
| Cursor and window motion | Cursor jumps; splits snap | Animated cursor, focus highlight, split and resize animation, one motion setting that respects Reduce Motion | **Neoplex** | M8, M9c |
| Splits | Text separated by `│` characters. Rex sees nvim as *one* pane, so its pane chrome stops at nvim's edge. | Each nvim window is a native pane card with gaps, padding, focus edge and dimmed inactive panes | **Neoplex**: the headline feature | M9, M9c |
| Floats | Character borders, no shadow, no rounded corners, no blur | Native shadow and rounded clip, placed to the pixel (`win_float_pos`) | **Neoplex** | M9 |
| Transparency, blur, materials | Whole-window only (terminal setting) | Per surface: glass chrome, translucent cards, opaque text | **Neoplex** | M8 |
| Undercurl, italics, truecolor | Fine in Ghostty, varies elsewhere | Always, drawn by us | Even vs Ghostty | M2 |
| Glyph width (emoji, CJK) | Breaks when nvim and the terminal disagree on width | The grid decides width; glyphs are clipped or scaled, columns never move | **Neoplex** | M5 |
| Ligatures, font fallback, line spacing | Good in Ghostty | CoreText fallback, ligatures per highlight run, `linespace` | Even | M5 |
| Images | Neovim 0.13's `vim.ui.img` writes kitty graphics escapes to the TUI: PNG only, placed at screen cells, large images can stall the terminal, and fragile inside tmux. Works well in Ghostty. | `neoplex.nvim` replaces the `vim.ui.img` backend and sends the bytes over RPC; any format ImageIO reads, drawn as a layer in the right pane, scrolled smoothly | **Neoplex**, moderately | M12, open question 16 |
| Completion menu, cmdline, messages | Drawn as text in the grid | `ext_popupmenu`, `ext_cmdline`, `ext_messages` as native widgets | **Neoplex** | M10a–c |
| Tabs | A text row (`tabline`), or the terminal's own tabs that know nothing about tabpages | Native browser-style tab bar, top/bottom/left/right, from `ext_tabline` | **Neoplex** | M11 |
| Status line | A text row | Native status bar, extensible from Lua | **Neoplex** | M12 |
| Clipboard | OSC 52 or an outside tool | `"+`/`"*` straight to the pasteboard | **Neoplex** (small) | M3 |
| Menus, file dialogs, drag and drop | None (Ghostty pastes dropped paths as text) | Menu bar, Open With, drop files into a pane | **Neoplex** | M13a, M13b |
| Several OS windows | One terminal window per nvim, or tmux panes | A split can be popped out into its own OS window (`win_external_pos`) | **Neoplex** | M13c, open question 18 |
| Server lifecycle | `:restart` and `:connect` work in the built-in TUI | Same, without a flash, plus a native server switcher | Even on correctness, **Neoplex** on UI | M4b, M11 |

### What neither can do

Neovim still sends a monospace cell grid. Neither a terminal nor Neoplex
can show mixed font sizes inside a buffer (bigger Markdown headings, say)
or use proportional fonts without custom protocols or plugin cooperation.
That is Neoplex's real ceiling. Multigrid plus our own rendering gets us
everything below it. Whether to push past it is open question 17.

### Where the terminal still wins

- **SSH from anywhere.** A terminal works on any machine you can reach.
- **Persistence.** tmux (or Rex's server) keeps a session when you close
  the window.
- **No install.** Every machine has a terminal.

Neoplex's answer, all in Phase A (M4b), so it is not a later promise:

- `:connect ssh://host` runs nvim on the remote machine and attaches the
  local GUI over the UI protocol. Only the protocol crosses the network;
  rendering, fonts and the keyboard stay local.
- `:detach` and `neoplex --server <addr>` give tmux-style persistence
  without tmux, and `:detach!` survives a Neoplex crash or a dropped
  tunnel.
- Neoplex doesn't replace the terminal for machines you only visit once.
  It doesn't try to.

## The pitch

> Neovim in a terminal is one pane. Neoplex makes every Neovim split,
> float, tab, cmdline and status line a native Mac surface, with smooth
> scrolling, every key and IME working, and remote servers you attach to
> instead of SSH into.

In one line for the README: **the Rex look, applied to Neovim's own
windows, not around them.**

## What this means for the roadmap

1. **Pane chrome (M9c) is the headline.** It is the one thing neither
   Ghostty nor Rex can ever do, because both see nvim as a single grid.
   Open question 13 already moves multigrid (M9) before window polish
   (M8); this doc is another reason to.
2. **M3 must win on input, not just reach parity.** Its exit test now
   includes the keys a terminal merges, and no Esc delay. If Neoplex
   types worse than Ghostty with the kitty protocol, nothing else matters.
3. **Don't compete where Ghostty is already good.** Ligatures, truecolor
   and undercurl must be correct (M2, M5), but they aren't a reason to
   switch. Don't spend polish time there before M9c.
4. **Images use Neovim's own API.** Neovim 0.13 added `vim.ui.img`
   (experimental), and its docs invite replacing the backend. Neoplex
   provides that backend (M12), so every plugin that uses `vim.ui.img`
   shows images in Neoplex with no extra work. Mixed font sizes and
   pop-out windows still need a design: open questions 17 and 18.
5. **Remote is a feature, not a gap.** `:connect ssh://` (M4b) is how
   Neoplex answers "but I work over SSH". Its exit test should be run
   over a real network link, not only localhost.
