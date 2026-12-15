# neoplex

A native macOS client for Neovim (AppKit, with a Metal renderer and CoreText as its reference),
and a Windows client in C# and WinUI 3 ([windows/](windows/README.md)).

## Build and run

Needs macOS 14+, Swift 6 and Neovim 0.13+.

```sh
swift build
.build/debug/Neoplex [--compare] [--record session.nvrec] [--log-events] [--renderer metal|coretext] [files...]
.build/debug/neoplex-replay session.nvrec   # print the grid snapshot a recording ends with
scripts/test.sh                             # run the tests
scripts/bundle.sh                           # wrap the build in .build/Neoplex.app
swift run -c release neoplex-bench          # time full-frame draws with both renderers
open .build/Neoplex.app --args --allow-old-nvim
```

The bundle (`dev.neoplex.Neoplex`) exists so UI automation can target the
app.

The window draws the grid and takes keyboard input, IME and the
clipboard, resizes, draws nvim's cursor shapes and opens files from
Finder. `:restart`, `:connect` and `:detach` keep the window open;
Server › Switch Server… (⇧⌘O) lists the servers `:connect` knows, and
`--server <addr>` attaches a window to a running server.
Option as Meta is off by default; turn it on under Neoplex › Option Key
as Meta.
`--compare` prints a `nvim --server … --remote-ui` command that attaches
Neovim's own TUI to the same session, so you can drive it from a terminal.
Against an older nvim, add `--allow-old-nvim`.
The grid is drawn with Metal. View › Renderer switches to CoreText, the
reference it is compared against, and `--renderer` picks one for a single
run.

## Rules that hold everywhere

- **Neovim is the source of truth.** The GUI never decides cell widths,
  cursor position or layout. It draws what the grid says.
- **`:restart`, `:connect` and `:detach` work every time**: the window
  stays open, keeps its size and reattaches without a crash dialog.
- **One spec, two apps.** Both apps replay `fixtures/replay/` to a
  byte-identical `.snapshot` and read keys from `fixtures/keys.json`.
  Change a format in both apps in the same commit.
- Minimum Neovim is 0.13.0 (`--allow-old-nvim` overrides it). nvim is
  found, never bundled.

## Remaining work

### Mac

- **Exit tests by hand** for what is built but not yet checked by eye:
  - Fonts: a font with ligatures, a CJK file, an emoji-heavy Markdown
    file and `:set guifont=…` at runtime all line up with `--compare`.
  - Mouse: select text, drag split borders, click the statusline and
    tabline, flick-scroll a long file.
  - Metal: frames match CoreText.
- **Multigrid:** `ext_multigrid` with `win_pos`, `win_float_pos`,
  `win_external_pos`, `win_hide`, `win_close`, `msg_set_pos`; mouse on
  real grid ids. Float borders: native shadow and rounded clip, leaving
  nvim's character borders alone. *Exit:* hover docs, Telescope, LSP
  signature help, diagnostics floats, `:help` in a split.
- **Pixel-smooth scrolling** from `win_viewport.scroll_delta` (not
  `grid_scroll`), with scrollback rows and a spring; long jumps animate
  one screen; trackpad text follows the fingers; snaps to the grid at rest.
- **Pane chrome (the Rex look):** each window a card with gaps,
  separators hidden, padding, a focus edge, dimmed inactive panes, drag a
  divider to resize, pane headers (always, on hover, hidden).
- **`ext_popupmenu`, `ext_cmdline`, `ext_messages`**, each with its own
  setting. Leave messages alone while noice.nvim is active.
- **Tab bar in the window chrome** from `ext_tabline` (tabpages):
  Top, Bottom, Left or Right; browser-tab look; show/hide (Always, more
  than one tab, Never); click, close, drag to `:tabmove`, ⌃Tab cycling, a
  tab overview; a server switcher next to the tabs; survives `:restart`.
- **Native status bar and `neoplex.nvim`:** segments sent over
  `rpcnotify`, built-in providers (mode, file, git, diagnostics, LSP,
  position), `require("neoplex").statusbar.register(...)`, throttled in
  Lua, tab label overrides with the same protocol, optional native
  `vim.ui.select()` for `:connect`. Needs a written protocol spec first.
- **Mac citizenship:** settings pane; Open With, file associations and a
  `neoplex` CLI; ⌘Q runs `:confirm qa`; multiple windows (one nvim each)
  and a Dock menu of running servers; signing, notarization and Sparkle
  updates; VoiceOver access to the grid.
- **Workspaces:** a folder or worktree plus its own nvim on a stable
  socket under `stdpath('run')` (`neoplex.<folder>.<hash>`, mind the
  104-byte path limit); servers labeled by folder, repo and branch;
  recents (root, socket, frame) in the Dock menu and Open Recent; New
  Worktree…; opening a workspace that has a window focuses it;
  `neoplex <dir>`. Closing a window detaches by default; servers Neoplex
  didn't start show in their own section. *Exit:* two worktrees side by
  side; quit, reopen one from the Dock: same server, buffers and frame.
- Record replay fixtures for multigrid, the ext_* events and tabs as they
  land, so Windows inherits them.

### Windows

- **Checks by hand** for first passes not yet tried by eye: a file
  against Windows Terminal at 100% and 150%; a TUI in `:terminal`;
  Japanese and Chinese IMEs; `"+y` / `"+p` with CRLF; dragging between a
  100% and 150% monitor; ten `:restart`s with splits and a float;
  `:restart!` and `:restart +qall!`; the tabpage strip; multigrid and
  smooth scrolling; server identity, the right-click menu and Create….
- **WSL:** measure latency through `wsl.exe` against nvim.exe; watch the
  30 s distro grace period; decide on distro → distro `:connect` through
  `/mnt/wsl`; check the bridges from an MSIX install.
- **Fonts and mouse:** DirectWrite lookup by family and full name
  (`guifont=JetBrains_Mono_Bold`) without silent substitution,
  ligatures, emoji in one cell, box drawing shared with the Mac; touchpad
  scrolling where text follows the fingers.
- **Direct3D renderer** replacing Win2D: instanced quads, a DirectWrite
  glyph atlas, composition swap chain, frame-latency waitable;
  pixel-diffed against the reference; a `neoplex-bench` port.
- **Window polish (the Notepad look):** the menu bar row, a Notepad-style
  status bar, transparency (with a ClearType/grayscale switch), cursor
  animation, float blending, pane chrome in Fluent tokens. *Exit:* side
  by side with Notepad, a Windows user would take it for an inbox app.
- **Tabpage strip:** a modified dot, a context menu, an overview, a
  showtabline setting, Lua overrides.
- **`ext_cmdline`, `ext_messages`**, and the status bar from
  `neoplex.nvim`.
- **Servers:** Remove worktree (explicit, server stopped, tree clean,
  confirm, never delete a branch); exact jj workspace name
  (`jj workspace list -T 'name ++ "\n"'`) and bookmark or change id; ref
  updates by file watching; dirty state and ahead/behind; stable pipe
  names (`\\.\pipe\neoplex.<folder>.<hash>`).
- **Settings to add:** quit (detach from all, quit started servers, ask;
  plus a per-tab toggle), resume (restore, restore without starting,
  start fresh; start selected, all or none; `--no-restore`), worktree
  location pattern (`{parent}/{repo}.{name}` by default, per destination),
  remappable app shortcuts, keyboard shortcuts for servers and tabs.
- **Windows citizenship:** file associations, "Open with Neoplex", a
  `neoplex` execution alias, single instance; the taskbar jump list as
  the Dock menu; MSIX with the bundled ConPTY (check it from inside the
  package), signing, winget and updates; Narrator through UI Automation.
- **Workspaces**, as on the Mac, per host: stable sockets in each distro
  and named pipes on Windows; recents in the jump list.
- **SSH host:** Neoplex runs `ssh` with the shared relay, so the switcher
  and `--server ssh://…` reach Linux hosts from an `nvim.exe` window.
- **.NET:** try runtime async (.NET 11) and Native AOT or ReadyToRun for
  startup. Any perf change has to show up in
  the benchmarks (`windows/tools/Neoplex.Benchmarks`).

### Ideas, both apps

- **Server sidebar:** every server grouped by repo, with agent and build
  activity as glyphs and an Activity pane
  ([mockups](https://claude.ai/artifact/LECjU4jqFy6L4Dz2xB6dYQ)).
- **Program status over OSC:** builds and agents in `:terminal` report
  working, blocked, done or failed through `TermRequest`, injected on
  connect, feeding the sidebar and tab badges.
- **Working directory and VCS on the Mac:** the `chdir` event, the repo
  root, branch or jj change, refreshed on FSEvents; Windows already asks
  nvim through `identity.lua`.
