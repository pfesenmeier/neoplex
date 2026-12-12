# Neoplex roadmap

A native macOS client for Neovim, built as a stack of milestones.

**Principles**

- **Correct first, pretty second.** Plain CoreText drawing until the
  protocol handling is right. Metal and polish come after.
- **Every milestone can be daily-driven** from the end of Phase A on. You
  decide when to move on by using it, not by finishing a checklist.
- **Neovim is the source of truth.** The GUI never decides cell widths,
  cursor position or layout. It draws what the grid says.
- **Infrastructure before features.** Record/replay and compare mode
  exist from milestone 1, not as habits added later.

**Hard requirements**

These are not nice-to-haves. Other Neovim GUIs skip them or do them
badly, and they are a large part of why Neoplex exists. A build that
misses one of them is not done, whatever the milestones say.

1. **`:restart`, `:connect` and `:detach` work, every time.** Neovim
   0.12 added these, and many GUIs either ignore the `restart` and
   `connect` UI events (leaving a dangling server, or treating the closed
   channel as a crash) or handle them with a visible flash, a lost window
   size or lost state. In Neoplex the window stays open, keeps its size
   and position, and reattaches without a crash dialog. `:detach` closes
   the window quietly and leaves the server running. `:connect` with no
   argument, and `ssh://` addresses, work too. See M4b.
2. **A custom tab bar in the window chrome**, horizontal or vertical,
   that looks like browser tabs, in the spirit of Rex's toolbar
   ([design/rex.md](design/rex.md)). It is drawn natively, not as a text
   row in the grid. The chrome can show and hide the bar, and you can
   click and cycle through tabs. See M11.
3. **A server switcher in the chrome** that lists the Neovim servers
   Neovim knows about (`serverlist({info = true})`, plus SSH hosts, the
   same list `:connect` shows) and connects to one with a click. See
   M4b and M11.
4. **A slick native status bar**, plus a plugin API so the status bar
   (and the tab bar) can be customized from Lua, by your config and by
   third-party plugins. See M12.

Each milestone has a **Goal**, **Scope**, **Exit test** and, where it
helps, **Watch out**. Background is in [review.md](review.md),
[architecture.md](architecture.md), [testing.md](testing.md) and
[open-questions.md](open-questions.md).

---

## Phase A: first usable build (M1–M4b)

These milestones are one unit. M1–M3 can't be daily-driven by
themselves. **Gate A:** after M4b, edit real code in Neoplex for a full day.

### M1. Talk to Neovim
**Goal:** a reliable RPC channel and process lifecycle.

**Scope**
- AppKit app shell. One `Session` object per window, which owns one nvim
  process, even though only one window exists for now.
- Read the login-shell environment (`$SHELL -l -c env`) and spawn
  `nvim --embed --listen <socket>` with it. Pass app arguments through as
  files to open.
- msgpack codec, including ext types for Buffer, Window and Tabpage, plus
  an RPC layer for requests, responses and notifications in both
  directions. **Reply to every request from nvim**, sending an error for
  any method you don't know.
- `nvim_set_client_info`, then `nvim_ui_attach(cols, rows, {ext_linegrid,
  rgb})`.
- Split `redraw` batches into typed events. Nothing is rendered yet.
- Lifecycle: exit when nvim exits, show an error when nvim crashes or is
  missing or too old, and log stderr.
- **Infrastructure:** `--record <file>` writes the raw bytes from nvim with
  timestamps. `--compare` prints the `nvim --server … --remote-ui` command.
  See [testing.md](testing.md).

**Status (2026-12-08):** built. Until M3 adds keyboard input, drive the
session through `--compare`.

**Exit test:** the app logs typed redraw events. `:q` quits the app.
`:!which rg` finds tools from your shell PATH. Killing nvim with
`kill -9` shows an error, not a hang.

### M2. Draw the grid with plain CoreText
**Goal:** a pixel-correct static grid.

**Scope**
- Grid model, kept separate from the view and **keyed by grid id** (only
  grid 1 exists until M9).
- Events: `grid_resize`, `grid_line` (with repeat counts, omitted hl ids
  and `""` wide-character halves), `grid_scroll`, `grid_clear`,
  `grid_cursor_goto`, `grid_destroy`, `hl_attr_define`,
  `default_colors_set`, `flush`. Store `mode_change` and `option_set`
  values even though nothing uses them yet.
- Attributes: foreground, background, special, reverse, bold, italic,
  strikethrough, and every underline style (undercurl can be drawn
  simply for now).
- A `Renderer` protocol that takes a frozen snapshot of the model. CoreText
  is its first backend.
- A simple block cursor at the `grid_cursor_goto` position.
- Window size is fixed for now.
- Record frame times as the performance baseline for M7.

**Status (2026-12-08):** built. The grid model is `NeoplexCore/Model`,
the CoreText backend is `NeoplexRender`. Recordings in `fixtures/replay`
replay to their committed snapshots and match the screen text nvim
reported while recording. First baseline (debug build, 80x24, full redraw
per frame, nvim 0.12.7): p50 6.1ms, p95 11.3ms. This counts only CPU
time inside `GridView.draw(_:)`, not layer upload or compositing, so it
leaves out where Metal will differ most. Re-measured from a release
build in M7 (`neoplex-bench`; see M7's status). Checked by eye with the
author's own config and colorscheme; the three-colorscheme comparison
against the terminal is still to do.

**Exit test:** `neoplex some/file.swift` looks the same as the terminal
(check with `--compare`) for three colorschemes, including one that uses
undercurl. Recorded sessions replay to the expected grid snapshots.

### M3. Keyboard input and clipboard
**Goal:** you can type everything you type in a terminal.

**Scope**
- `keyDown` → `nvim_input` notation, with escaping (`<lt>`, `<Bslash>`,
  `<Bar>`), modifiers (`<C-…>`, `<M-…>`, `<D-…>`, `<S-…>`), function
  keys and the arrow and navigation keys.
- **Cmd-key policy:** the app keeps a fixed set of shortcuts (⌘Q ⌘W ⌘N ⌘H
  ⌘M ⌘, ⌘`). Every other Cmd chord goes to nvim as `<D-…>`. This is
  handled in `performKeyEquivalent`.
- An "Option as Meta" setting, with left and right Option separate.
- `<C-…>` chords use the layout-independent key, so they work on non-US
  layouts.
- `NSTextInputClient`: dead keys, and IME marked text drawn over the grid
  at the cursor.
- Clipboard: `"+` and `"*` work, through pbcopy/pbpaste or a `g:clipboard`
  provider that calls the GUI over RPC.

**Status (2026-12-08):** built. `KeyTranslator` (`NeoplexCore/Input`) turns
key presses into notation and is covered by a table test; `GridView`
feeds it from `NSEvent` and implements `NSTextInputClient`. Option as Meta
lives in the app menu (Option Key as Meta) and in UserDefaults
(`OptionAsMeta`: none, left, right, both; default none). The clipboard is a
`g:clipboard` provider that calls the GUI over RPC
(`neoplex.clipboard_set`/`_get`) and falls back to pbcopy/pbpaste when no
Neoplex UI is attached; a config that sets `g:clipboard` wins. ⌘W, the
close button and ⌘Q send `:confirm qa` rather than killing nvim (ahead of
M13b). Checked by driving the app: typing with `<` and `\|`, `<C-a>`,
`<D-k>`, `"+yy` to the Mac clipboard, `"+p` from it, and ⌘W's save prompt.
Dead keys, Japanese IME and a day of real editing are still to do by hand.

**Exit test:** edit real code for a day. Check `<C-w>`, `<D-s>`, `<M-j>`,
`<lt>`, dead-key `é`, Japanese IME, and yank and paste between Neoplex and
another app.

### M4. Cursor and resizing
**Goal:** the window behaves like a normal Mac window.

**Scope**
- `mode_info_set` and `mode_change`: block, vertical and horizontal cursor
  shapes, `cell_percentage`, cursor `attr_id` (0 reverses the cell), blink
  timings, `busy_start`/`busy_stop`.
- Resizable window. Call `nvim_ui_try_resize` (debounced during live
  resize). Until the matching `grid_resize` arrives, draw the grid
  anchored top-left and fill the rest with the default background.
- Refine IME `firstRect(forCharacterRange:)` using the cursor's pixel
  position.
- Open files from Finder (`application(_:open:)`), sending them to the
  running session.

**Status (2026-12-08):** built. `Model.cursorStyle` (`NeoplexCore/Model/CursorStyle.swift`)
picks the current mode's shape, size, highlight and blink, with the TUI's
defaults (25% for a bar or underline when `guicursor` gives no size; any
zero blink timing means no blink). The CoreText backend draws the block in
the cursor highlight's colors, falling back to the reversed cell, and
draws bars and underlines over the text; nothing is drawn while busy.
`GridView` blinks only in the key window and restarts the blink when the
cursor moves or changes style. The window resizes in whole cells, has a
20x4 minimum and remembers its frame; the view asks for
`nvim_ui_try_resize` at most every 50ms during a live resize and once
more when it ends. The IME rect is clamped to the view while the grid and
window sizes differ. Files from Finder, the Dock or `open -a` go through
`application(_:open:)` and are opened with `:drop`; ones that arrive
before nvim is attached are queued, and `NSTreatUnknownArgumentsAsOpen` is
off so command-line files aren't opened twice. `scripts/bundle.sh` declares
text and data document types so Finder offers Neoplex in Open With.
Checked by driving the app: a corner drag back and forth took the grid
from 80x24 to 59x17 with a clean redraw, insert mode showed a bar,
replace mode an underline, and `open -a` added a file to the running
session. Blink timing, Japanese IME placement and a ten-second fast drag
are still to check by hand.

**Exit test:** switching modes shows the right cursor. Dragging the window
corner quickly for ten seconds never garbles the grid.

### M4b. Restart, connect and detach
**Goal:** Neovim's UI lifecycle commands work as well as they do in the
built-in TUI (hard requirement 1).

**Why in Phase A:** `:restart` is something you run daily (after
changing your config or updating plugins), so Gate A needs it. It also
changes the shape of `Session`: a session outlives any one connection
to nvim, and that is cheaper to build in now than to retrofit.

**Scope**
- A second transport: attach over a **Unix socket** as well as the
  `--embed` stdio pipes. After a restart the new server is not our child
  process, so it can only be reached through its socket.
- `Session` owns the window and the model; the nvim connection inside it
  can be replaced. A closed channel only means "exit" or "crash" when no
  `restart` or `connect` event came before it.
- **`restart` event** (`["restart", listen_addr, chan_config]`, the
  0.13 form): wait for the old channel to close, connect to
  `listen_addr`, call `nvim_chan_set(0, chan_config)` on the new server
  (this carries over `:detach!` and the stored `addr`), then send
  `nvim_set_client_info` and `nvim_ui_attach` with the window's current
  size and the same `ext_*` options. Keep drawing the last frame until
  the new server's first `flush`, so there is no blank flash. `:restart`
  restores the session (layout, buffers); `:restart!` doesn't; `ZR` and
  `:restart +cmd` go through the same path.
- **`connect` event** (`["connect", server_addr]`): connect to
  `server_addr`, call `nvim_chan_set()` with `addr = server_addr` (so a
  later `:restart` reconnects through it), and attach with the current
  size. If it can't be reached, show an error in the window and offer to
  go back to the previous server (if it is still running) or close.
  Note that in 0.13 `:connect` stops the old server when this was its
  only UI, unless the UI is detachable, and `:connect!` no longer exists.
- **`:connect` with no argument** shows a `vim.ui.select()` menu of the
  servers from `serverlist()` plus hosts from `~/.ssh/config`, ordered
  by last activity. It must work out of the box. `neoplex.nvim` (M12)
  can later route it to the native switcher.
- **`ssh://` addresses** (`:connect ssh://host`, `remote-ssh`): Neovim
  runs the remote server and the GUI gets a `connect` event for an
  address it can reach. Check what that address looks like (a local
  tunnel socket) and make `:restart` on a remote server reconnect.
- **`:detach`**: the server closes the channel without a lifecycle
  event first. Close the window without an error, and leave the server
  running. Tell `:detach` apart from a crash by the process still being
  alive and its socket still answering. `:detach!` marks this UI as
  detachable, so an unexpected disconnect (a crash of Neoplex, a dropped
  SSH tunnel) leaves the server running to reconnect to.
- **Server discovery:** ask the current server for
  `serverlist({info = true})`, which returns each known server's `addr`,
  `pid`, `own` and `active` (its `v:useractive`), and merge in SSH hosts
  from `~/.ssh/config`. When no server is connected (at launch, or after
  a failed connect), scan Neovim's socket directory
  (`${XDG_RUNTIME_DIR:-$TMPDIR}nvim.$USER/*/nvim.*.0`) instead. The model
  for this list lives in `NeoplexCore` so the switcher (M11), the menu bar
  and the command line share it.
- **A minimal switcher now:** a menu item and shortcut that list the
  known servers, mark the current one, and connect on selection by
  running `:connect <addr>` (so nvim's own rules about stopping or
  keeping the old server apply). M11 turns it into chrome.
- Reset per-connection state on every reattach: highlight table, grids,
  mode info, options, `ext_tabline` and status bar state, and the RPC
  request ids. Settings and window geometry carry over.
- `neoplex --server <addr>` attaches a new window to a running server
  (the other half of `:detach`). When a window attached this way closes,
  it detaches instead of quitting nvim.
- Record/replay: a recording spans a reattach, and marks where the
  connection changed.

**Status (2026-12-08, nvim 0.13.0-dev-2260):** built. `NvimSession`
(`NeoplexCore/Nvim/NvimSession.swift`) owns one window's connection and
swaps its `NvimClient` on `restart` (after the old channel closes,
retrying the new socket for up to 10s, restoring `chan_config` with
`nvim_chan_set`) and `connect` (at once, setting `addr`). Lifecycle events
skip the redraw batcher, since no flush follows them. The first batch of
each new connection is marked fresh, and the app starts that one from an
empty model, so the old frame stays up until the new server's first
flush. `NvimSocket` is the second transport (Unix path or `host:port`).
The embedded nvim now uses its default `--listen` address, so `:connect`
and other nvims can find it. How a channel closed is worked out in
`NvimClient`: a child's exit status; for a socket server, a `VimLeave`
notification Neoplex installs (clean exit), else a still-live local pid
(detached), else lost (the crash error). `:connect` and `:detach` are sent
as typed `<Cmd>` input after `nvim_ui_set_focus(true)`, because nvim
applies them to its "current UI"; through `nvim_command` the menu's
connect failed with E5768 once another client had used the server. Window
focus is reported to nvim (`FocusGained`/`FocusLost`). A window quits
servers it started (directly or by restart) and detaches from others;
`--server <addr>` attaches without spawning. Server › Switch Server…
(⇧⌘O) pops up the list from `ServerDiscovery`: the current server's
`serverlist({info = true})` and SSH hosts, or a socket-dir scan when none
is attached. A failed attach shows a sheet offering Go Back (when the
previous server still runs) or Close Window. Recordings (format v2) mark
each connection; replay resets the model at each mark.
`NvimSessionTests` cover the exit test below except SSH. Checked in the
app on nightly: three `:restart`s with a split (window kept its size,
splits back, only the newest server left), the Server menu listing two
servers and `ssh://orb`, connecting from the menu (nvim stopped the old,
non-detachable server), closing the window detaching and leaving the
server up, `--server` reattaching, and `kill -9` showing the crash error.
Not yet checked: `:connect ssh://<host>` and `:restart` there (no SSH
host to test against), ten restarts in a row by eye for a flash, and a
float coming back (nvim's session file doesn't save floats, so it
doesn't come back in the TUI either).

**Exit test:** `:restart` ten times in a row, with splits and a float
open: the window never closes, flashes empty, changes size or shows an
error, and the layout comes back each time (with `:restart!` it comes
back empty). `:restart +qall!` with unsaved changes discards them and
restarts. `:detach!` survives `:restart`. `:connect` to a second
`nvim --listen` server, then back. Bare `:connect` lists both servers
in activity order. `:connect ssh://<host>` works, and `:restart` there
reconnects. The switcher menu lists the same servers as `:connect`.
`:detach`, then `neoplex --server <addr>` gets you the same session.
`kill -9` on nvim still shows the crash error from M1.

**Watch out:** the `restart` event and the channel closing can arrive
close together, and the new server may not be listening yet when the
event arrives: retry the socket briefly instead of failing on the first
attempt. Never leave the old server running after a successful restart
(the "dangling process" the Neovim docs warn about). Re-check these
events against `:h ui-event-restart` and `:h :connect` when bumping the
minimum Neovim version; they changed between 0.12 and 0.13.

Also from plex.nvim's leaked test servers (2026-12-08, nvim 0.12.7 and
0.13-dev alike):
- A server's socket accepts connections **before its config has
  finished loading**. "The socket answers" does not mean "ready".
- A **notification** sent to a server that is still starting, on a
  channel closed right after, is dropped: a `qa!` sent that way never
  runs. A **request** is held until startup ends and then runs. Send
  anything that matters as a request, and keep the channel open until
  the answer (or the close) comes back.
- While a server is busy starting, new connections can be refused. A
  refused connect is not proof the server is gone: check the process
  (or wait for its channel to close) before treating it as stopped, and
  never delete the socket of a server that may still be running, or it
  can never be reached again.

> **Gate A:** Neoplex is your editor for a full day. Write down every
> moment you went back to the terminal. That list decides what comes next.

---

## Phase B: make it right (M5–M6)

### M5. Fonts
**Goal:** your font, rendered correctly, in any script.

**Scope**
- `guifont` (in `Name:h14` form, with `_` for spaces and comma-separated
  fallbacks) and `linespace` from `option_set`. A change recomputes the cell
  size and resizes the grid.
- Text size shortcuts: ⌘+ and ⌘− make the text one point bigger or
  smaller, and ⌘0 returns to the size the session started with. They set
  `guifont` in nvim rather than changing the font in the GUI, so nvim stays
  the source of truth and the normal `option_set` path does the resize.
  These join the fixed set of shortcuts the app keeps (M3's Cmd-key policy),
  so `<D-=>`, `<D-->` and `<D-0>` no longer reach nvim.
- Bold, italic and bold-italic: use real faces where they exist,
  synthesized ones where they don't.
- Fallback through CoreText's cascade list. Wide characters and emoji
  follow **the grid's** width: clip or scale glyphs, and never move
  columns.
- Ligatures: shape runs of cells that share a highlight id, and break the
  run at the cursor.
- Layering: shaper → positioned glyph runs → renderer backend. M7 reuses
  the shaper unchanged.

**Status (2026-12-09, in progress):** code and unit tests written; the
exit test hasn't been run by eye yet. `GuiFont` (`NeoplexCore/Model`)
parses and writes `guifont`: `_` or `\ ` for spaces, `\,` and `\:`
escapes, `hN` with decimals, `b`/`i`, and other options kept so they
survive a size change. `FontSet` (`NeoplexRender`) turns it and
`linespace` into four faces and the cell metrics. The first font that
exists is the main one, and the rest become its cascade list. "SF Mono"
and the generic "monospace" mean the system monospaced font, since macOS
doesn't list SF Mono by name. That matters because nvim 0.13's own macOS
default is `SF Mono,Menlo,Monaco,Courier New,monospace`. An error is
echoed in nvim only when no font in the list exists. A family without a
bold or italic face gets a stroked bold and a slanted (about 12°)
italic. `linespace` is split above and below the text. `Shaper` turns a
run of cells into `GlyphRun`s (font, glyphs, positions, scale), cached
per cell texts and face, so M7 can draw the same runs. Ligatures and
contextual alternates are on, and spaces stay in the shaped string: the
M2 renderer dropped them, which joined `- >` into an arrow in fonts like
0xProto. A cell's glyphs that overflow the room they have (up to the next
cell with glyphs of its own) by more than 15% of a cell are scaled down
around that cell, never moved. All backgrounds are now drawn before any
text, so a colored row doesn't cover the descenders above it. `Session`
rebuilds the renderer when `guifont` or `linespace` changes and sends
the grid size that fits the window. The window keeps its size: trimming
it to whole cells shrank it a little on every ⌘+/⌘−. View › Bigger/Smaller/Actual Size (⌘+ or ⌘=, ⌘−, ⌘0) set
`guifont` in nvim with `nvim_set_option_value`. ⌘0 goes back to the size
`guifont` had before the last ⌘+/⌘−, that is, the size your config set.
Checked over the socket: `:set guifont=Menlo:h16 linespace=4`, a missing
first font with a fallback, and back to the config's 0xProto. Each one
rebuilt the cell size and resized the grid. In the app, View › Bigger,
Smaller and Actual Size, and the ⌘+ ⌘− ⌘0 keys, all worked by hand.
`BoxDrawing` draws U+2500–U+259F (lines, including heavy, double, dashed,
rounded and diagonal ones, then blocks, shades and quadrants) and the
Powerline separators U+E0B0–E0B4 and E0B6 as shapes that fill the cell.
The font's glyphs for these are sized to the font, so with a tall line
height (0xProto 12 has 19-point rows) vertical lines and borders broke
between rows. The shaper sees those cells as blanks. Checked in the app:
light, heavy, double and mixed boxes, a float with a rounded border,
blocks and Powerline arrows all join up.

**Exit test:** your own font with ligatures, a CJK file, an emoji-heavy
Markdown file, and `:set guifont=…` changed at runtime. All of them line up
with `--compare`. ⌘+, ⌘− and ⌘0 change the text size and the grid follows.

### M6. Mouse and scrolling
**Goal:** the mouse works the way Neovim expects.

**Scope**
- `nvim_input_mouse` for click, drag, release and multi-click, with
  modifiers. The grid id is 0 for now.
- Trackpad and wheel: accumulate pixel deltas into whole-line `wheel`
  events, with momentum. Scrolling moves by lines; pixel-smooth
  scrolling, including text that follows the fingers on a trackpad,
  waits for M9b.
- The pointer shape changes over separators and the statusline, where
  possible.

**Status (2026-12-09, in progress):** code and tests written; the exit
test hasn't been run by hand yet. Left, right, middle and the two side
buttons send press, drag (only when the cell changes) and release through
`nvim_input_mouse` on grid 0, with Ctrl, Alt, Cmd and Shift. nvim counts
double and triple clicks itself, which honours 'mousetime', so the GUI
sends no click count. Drags past the edge of the grid stay on the edge
cell. `ScrollAccumulator` (`NeoplexCore/Input/Mouse.swift`) turns
trackpad points into wheel events: one per 'mousescroll' lines of cell
height, so the text keeps up with your fingers (in steps of 3 lines with
the default `ver:3`; `set mousescroll=ver:1` for line by line). Momentum
counts the same as the gesture. A gesture is locked to the axis it starts
on, and a change of direction drops the leftover part of a line. Mouse
wheel deltas are lines, one wheel event each. The pointer shape comes
from `ScreenLayout`: a Lua call that reads `getwininfo()` for the current
tabpage, fetched again only when the pointer moves after a redraw. It
gives a text beam over buffer text, left-right arrows over vertical
separators, up-down arrows over statuslines (including the global one)
and horizontal separators, and an arrow over the tabline, winbars and the
command line. Floats count as text. The same call reads 'mousescroll'.
'mousemoveevent' sends `move` events, and 'mousehide' hides the pointer
while typing. Integration tests against a real nvim check the layout of
`:vsplit | split`, wheel scrolling and dragging a separator.

**Exit test:** select text, drag split borders, click in the statusline
and tabline, flick-scroll a long file. It should feel good, but it doesn't
have to be pixel-smooth.

---

## Phase C: make it fast and pretty (M7–M8)

### M7. Metal renderer
**Goal:** a GPU backend that produces the same frames as CoreText, faster.

**Before starting:** compare M2's frame-time baseline (re-measured from a
release build, see M2) against a target
(for example, 99th-percentile under 4 ms at 120 Hz). If CoreText with
per-row caching already meets it, decide whether M8 and M9b still need
Metal. They probably do.

**Scope**
- Glyph atlas, filled from M5's shaper, and instanced quads for
  backgrounds, glyphs and decorations.
- `NSView.displayLink` (macOS 14+). Render at most once per vsync, from the
  latest flushed snapshot.
- Choose the backend at runtime with a setting, and keep CoreText as the
  reference.

**Status (2026-12-09, in progress):** built and the default backend; the
pixel diff passes, the stress tests haven't been run by hand yet.
`FrameBuilder` (`NeoplexRender/Frame.swift`) turns a snapshot into an
ordered list of ops, and both backends paint that same list, so the
choices about colors, the cursor and runs are made once. `MetalRenderer`
draws every op as an instanced quad in one draw call, which keeps
CoreText's drawing order. Glyphs, box characters and dotted, dashed and
curly underlines are rasterized once with CoreGraphics into a
`GlyphAtlas` at the display's scale, with the pen's position inside its
pixel in quarters, so text lands where CoreText puts it. The shaders are
compiled from source at startup (a few milliseconds), since the Command
Line Tools have no offline Metal compiler. CoreGraphics thickens light text
more than dark ("font smoothing", five steps chosen from the text color),
which made colored text differ at first; `SmoothingLevels` finds the
steps by drawing a probe glyph and the atlas draws each glyph at its
color's step. That also follows the system setting when smoothing is off.
The diff (`MetalRendererTests`, scenes plus the recordings at 1x and 2x)
now shows a handful of differing pixels per frame at most.

The app draws Metal into a CAMetalLayer subview on `NSView.displayLink`.
The link is paused while nothing changes. A snapshot that arrives when
it is idle draws at once, and later ones wait for the next refresh.
During a live resize the frame is presented with the resize's Core
Animation transaction. IME marked text moved to an overlay view, so it
shows above either backend. View › Renderer (saved) and `--renderer`
choose the backend, and CoreText is used when there is no Metal device.

Release build (`neoplex-bench`, M-series Mac, a full redraw every frame
while scrolling a line per frame):

| Scene | CoreText CPU p50/p95 | Metal CPU p50/p95 | Metal GPU p50/p95 |
|---|---|---|---|
| 80x24, Menlo 15 | 0.70 / 0.74 ms | 0.49 / 0.81 ms | 0.18 / 0.31 ms |
| 189x59, 2 splits | 4.52 / 4.64 ms | 2.80 / 4.37 ms | 0.65 / 1.90 ms |
| 5K, 365x108, 4 splits | 15.7 / 16.0 ms | 3.81 / 4.13 ms | 1.75 / 2.20 ms |

So M2's re-measured baseline (CoreText, release) already met the 4 ms
target at 80x24 but missed it by 4x at 5K. Metal is around the target at
5K (p95 just over), with the GPU working in parallel. Full-width scrolls
reuse every row but one from the row cache. With vertical splits, scrolling
one window changes part of every row, so every row is rebuilt; caching
per window is the next step if that matters (M9 gives each window its
own grid anyway). Two things the bench draws that real use doesn't: every
frame is a full redraw, and nothing is skipped when a frame is unchanged.
In the app (60 Hz display, 75x17 window, scrolling with `<C-e>`), a
snapshot reached the screen in about 33 ms at p50 and 47 ms at p95.
Drawing at once when the link is idle, and two drawables instead of
three, brought that down from 46 ms. CoreText's latency hasn't been
measured the same way, so there's no comparison yet.

Still to check by hand: the stress tests below, a live resize, cursor
blink, switching View › Renderer back and forth, IME marked text over
Metal, and moving the window between a 1x and a 2x screen.

**Exit test:** a pixel diff between CoreText and Metal frames of the same
recorded sessions stays within tolerance. Stress tests: holding `j`,
repeated `<C-d>`, a full redraw in a layout with many splits, a 5K display
with an 11pt font.

### M8. Window polish
**Prerequisite:** the Rex touch point in [design/rex.md](design/rex.md)
has its "still to capture" checklist filled in (defaults and pixel sizes;
the setting names are already documented).

**Note:** M8 covers *window-level* chrome only. Rex's look is mostly about
*panes*, which needs multigrid, so pane chrome is M9c. Consider doing M9
before M8 (open question 13).

**Scope:** following Rex: Glass window material (`NSVisualEffectView`),
light/dark/auto color scheme, tinting the chrome from the colorscheme,
transparent titlebar, drop shadow, animated cursor (movement and blink
easing), and optional transparency, blur, saturation and brightness.
One animation-style setting (Snappy, Natural, Off) for every animation,
forced off when Reduce Motion is on.

**Status (2026-12-10, nvim 0.13.0-dev-2260):** done, ahead of M9 by choice (open
question 13). The Rex checklist was captured first: measurements and
screenshots are in [design/rex.md](design/rex.md) ("Measured from the app").
There is no titlebar: the window is one Rex-style card on a frame
(`ChromeView`), 8 pt margin, 11 pt corners, a 36 pt header holding the
traffic lights and the title, and at least 10 × 6 pt of padding around the
grid that also takes up the leftover pixels past the last whole cell, so
the window no longer resizes in whole cells. `ChromePalette` works out the
colors from nvim's background: Glass has a frame a little lighter than a
dark card, a dark hairline edge and a shadow; Classic a darker frame and a
faint light edge. View menu: Appearance (Auto, Light, Dark), Interface
Style, Tint with Colorscheme, Animation (Snappy, Natural, Off, forced off
under Reduce Motion), Transparency (Opaque down to 40%; the frame, card and default background
each cover their own part, so the window is equally see-through
everywhere; text stays opaque) and Blur Behind Window. Saturation and
brightness of the blur have no public API and are left out.

`CursorAnimator` slides the cursor between cells with a cubic ease-out
(80 ms Snappy, 150 ms Natural) and fades the blink (60 or 120 ms). A move
of two columns or fewer along one row jumps, so typing never waits on an
animation, and a move mid-slide starts from where the cursor is drawn. A
moving or fading cursor is drawn as a translucent overlay (`Frame.Op.faded`),
which both backends draw alike (`MetalRendererTests.animatedCursor`). The
display link now also paces CoreText frames while the cursor animates.

Side by side with Rex: `docs/design/m8-side-by-side.png`, on the local-only `screenshots` bookmark.
Checked by hand: a live resize (on the mini.starter screen, which turned up
stale pixels from the grid view's own layer showing through a growing window;
under Metal the view now has no backing store and fills its layer with nvim's
background, only when the window is opaque), full screen and back, dragging
by the header, the cursor animation while typing fast and its blink (which
follows `'guicursor'`, so by default only terminal mode blinks), a
translucent window with blur, and switching each View setting while nvim
runs.

**Exit test:** a side-by-side screenshot matches the mockup. The cursor
animation never lags behind typing.

---

## Phase D: native UI (M9–M12)

### M9. Multigrid
**Goal:** each Neovim window gets its own grid and layer.

**Scope**
- Attach with `ext_multigrid`. Handle `win_pos`, `win_float_pos`
  (anchors, `zindex`), `win_external_pos`, `win_hide`, `win_close`,
  `msg_set_pos`, and `nvim_ui_try_resize_grid`.
- Mouse input uses real grid ids.
- Float borders and shadows, following the chosen **border policy** (see
  [open-questions.md](open-questions.md)).

**Exit test:** hover docs, Telescope, LSP signature help and diagnostics
floats, `:help` in a split, and messages that scroll.

### M9b. Pixel-smooth scrolling
**Scope:** use `win_viewport` (with `scroll_delta`) to animate scrolling
within each window's layer. Handle scrolls larger than the window and
scrolls that land in the middle of an animation.

**Approach**
- **Trigger on `scroll_delta`, not `grid_scroll`.** `grid_scroll` also
  fires for edits (`dd`, `o`), so it can't tell a scroll from moved text.
  `win_viewport.scroll_delta` (Neovim 0.10+) is the number of lines the
  view really scrolled. It is only sent with `ext_multigrid`, which is
  why this comes after M9. *Source: `:help ui-multigrid`; Neovide added
  `scroll_delta` to Neovim for this purpose.*
- **Scrollback rows plus a pixel offset.** Each window keeps a buffer of
  rows larger than itself. On a scroll, the old rows move into the
  buffer, the content starts offset by `scroll_delta × cellHeight`, and
  the offset animates to 0, so the rows leaving the view slide out
  instead of disappearing. A scroll that arrives mid-animation adds its
  delta to the current offset. *Source: Neovide's renderer, which keeps
  a scrollback buffer for each window and animates it with a critically
  damped spring.*
- **Limit long jumps.** For `G`, `gg` or a jump of many screens, fill in
  only the last stretch (about one screen) and animate that distance.
  *Source: Neovide's `neovide_scroll_animation_far_lines` and
  `neovide_scroll_animation_length` settings.*
- **One easing, shared with M8.** Spring or ease-out curve, driven by
  the display link from M7. It follows M8's animation-style setting
  (Snappy, Natural, Off) and is off under Reduce Motion. *Source:
  goneovim's `SmoothScroll` / `SmoothScrollDuration` and Neovide's
  animation length setting.*
- **Trackpad: text follows the fingers.** M6's `ScrollAccumulator` sends
  whole wheel events and drops the leftover fraction of a line. Here,
  draw that fraction as a pixel offset during the gesture and momentum
  (`NSEvent.phase` / `momentumPhase`), and send a wheel event each time
  the offset crosses a line. Neovim never sends the line just past the
  visible edge, so one option is a grid one row taller than the pane
  (`nvim_ui_try_resize_grid`) with the extra row clipped. That trick is
  untested: check it against 'scrolloff'. *Source: `NSScrollView`
  responsive scrolling as the feel to match; goneovim's trackpad pixel
  scrolling.*
- **Snap to the grid at rest.** When the offset reaches 0, draw only from
  the grid, with no buffered rows left. A `--compare` pixel diff checks
  this.
- **Not the same thing:** Neovim's `'smoothscroll'` option scrolls wrapped
  lines one screen line at a time, not pixel by pixel. Test with it on,
  since it changes what `scroll_delta` reports for wrapped lines.

**Exit test:** flick-scroll and `<C-d>` animate smoothly. When the
animation ends, the result matches the grid exactly.

### M9c. Pane chrome (the Rex look)
**Goal:** Neovim splits look and feel like native panes, following
[design/rex.md](design/rex.md).

**Scope**
- Each window grid is drawn as a pane surface (a card) with a gap
  between panes, in Comfortable or Compact spacing.
- Hide nvim's separator characters; the separator cell becomes the gap.
  Horizontal gaps follow the layout decision in design/rex.md.
- Padding X / Y inside each card, filled with the window's `Normal`
  background.
- Focus: an edge highlight on the current pane (color, opacity, and
  fade/move/instant animation), plus separate content and surface
  opacity for unfocused panes. All are settings.
- Drag a divider to resize, mapped to `:resize` / `:vertical resize`
  or a mouse drag on the separator.
- Pane header: Always, On hover, or Hidden. Native header or `winbar`.

**Exit test:** a side-by-side screenshot with Rex at the same layout (2×2
splits, one float, one terminal buffer) reads as the same family.

### M10a. `ext_popupmenu`
**Exit test:** built-in completion (`<C-x><C-o>`) and the wildmenu with
`wildoptions=pum`. Note: nvim-cmp and blink.cmp don't use it.

### M10b. `ext_cmdline`
**Exit test:** `:`, `/`, `?`, `<C-r>=`, `input()` prompts, and nested
cmdlines (`<C-r>=` from `:`).

### M10c. `ext_messages`
**Exit test:** long error messages, `:messages`, "Press ENTER" prompts,
`:ls`, `confirm()` dialogs, and noice.nvim either disabled or coexisting.
Pin the Neovim version this code targets.

Each of M10a–c has its own setting, so you can switch one off when it
breaks.

### M11. Tab bar in the window chrome
**Goal:** a native tab bar that looks like browser tabs, horizontal or
vertical, part of the window chrome, plus the server switcher (hard
requirements 2 and 3). Rex's toolbar and tabs are the model
([design/rex.md](design/rex.md), "Toolbar and tabs").

**Scope**
- Attach with `ext_tabline`, so nvim stops drawing its own tabline row.
  What the tabs show (tabpages or buffers) is in
  [open-questions.md](open-questions.md).
- **Position setting:** Top (in the titlebar, next to the traffic
  lights), Bottom, Left or Right. Left and Right are a vertical sidebar
  of tabs with a resizable width, like vertical browser tabs. Changing it
  at runtime moves the bar and resizes the grid without a restart.
- **Browser-tab look:** each tab is a native shape with a title, an
  optional icon, a modified dot and a close button on hover. The active
  tab joins the content area; inactive tabs recede. Colors come from the
  colorscheme, like the rest of the chrome (M8). Horizontal tabs can
  fill the available space or keep a fixed width and scroll when there
  are too many.
- **Show and hide:** a toolbar button, a menu item (View → Show Tab
  Bar) and a shortcut toggle the bar. Settings: Always, Only with more
  than one tab (like `showtabline=1`), or Never. Hiding the bar gives the
  space back to the grid.
- **Interaction:** click to switch, middle-click or the close button to
  close, drag to reorder (mapped to `:tabmove`), double-click the empty
  area for `:tabnew`, and a context menu. Every action goes through
  nvim, so the bar always shows nvim's state.
- **Cycling through tabs:** next/previous buttons or a scroll on the
  bar, ⌃Tab / ⌃⇧Tab (mapped to `gt` / `gT` unless your config maps
  them), and a tab overview (a menu or popover listing every tab) for
  jumping straight to one when there are too many to see.
- **Server switcher:** a control in the chrome (next to the tabs, or at
  the top of a vertical sidebar) that shows which server this window is
  attached to and opens a list of known servers and SSH hosts from M4b's
  discovery, ordered by last activity, with the current one marked.
  Picking one runs `:connect <addr>`. The list also offers "New server"
  (a fresh embedded nvim in a new window) and "Detach". It
  refreshes when opened, so servers started elsewhere show up.
- **Customizable from Lua:** by default a tab shows what `ext_tabline`
  sends. Through `neoplex.nvim` (M12), a config or plugin can override a
  tab's label, icon, color and badge (for example the diagnostics count
  or "running" while a terminal job runs), using the same protocol as the
  status bar.
- Disable native `NSWindow` tabbing.
- The bar survives `:restart` and `:connect` (M4b): it redraws from the
  new server's first `tabline_update`.

**Exit test:** open, close, reorder and switch with the mouse and with
`gt`, `:tabnew`, `:tabclose`, in each of the four positions. Twenty tabs
in a horizontal bar and in a vertical sidebar stay usable, and the tab
overview reaches any of them. Toggling the bar resizes the grid
cleanly. With three `nvim --listen` servers running, the switcher lists
all three in activity order and connects to each one. A tab label
and icon set from Lua show up and stay correct across switching tabs and
`:restart`.

### M12. Native status bar and plugin API
**Goal:** a slick native status bar that you, and other plugins, can
customize from Lua (hard requirement 4).

**Prerequisite:** a written protocol spec at `docs/chrome-protocol.md`,
covering both the status bar and tab overrides (M11).

**Scope**
- **The GUI side:** a native bar drawn in the window chrome, not a text
  row in the grid. Segments on the left, center and right, each with
  text, an icon (SF Symbols or a Nerd Font glyph), colors and an
  optional click action. Segments animate when they appear, change and
  disappear (following the animation-style setting from M8), and long
  text truncates gracefully instead of pushing other segments off.
- **The plugin side:** a companion Lua plugin (`neoplex.nvim`) sends
  segments over `rpcnotify`. It sets `laststatus=0` when the GUI is
  detected, through `g:neoplex` or the client info.
- **Built-in providers:** mode, file name and status, git branch and
  diff, diagnostics, LSP clients, search count, macro recording,
  position and encoding. Each is on or off and placeable from config.
- **Extension API:** `require("neoplex").statusbar.register(...)` lets
  your config or a third-party plugin add a segment with its own update
  events, priority, colors and click handler. Updates are batched and
  throttled in Lua, so a noisy provider can't flood the RPC channel.
- **Per window or global:** works with `laststatus=3` (one bar for the
  window) and with per-window statuslines under multigrid (drawn in each
  pane's chrome, M9c).
- **Theming:** colors derive from the colorscheme's highlight groups by
  default, with overrides in config.
- **Native pickers (optional):** the plugin can override
  `vim.ui.select()` for the server menu that bare `:connect` shows, so
  it opens the native server switcher from M11 instead of a text menu.
  Off by default; the built-in menu must keep working without it.
- After `:restart` or `:connect` (M4b) the plugin runs again in the new
  server and resends everything. The GUI clears stale segments when the
  connection changes.

**Exit test:** your real config, with lualine off when `g:neoplex` is set.
Nothing goes stale when switching windows, modes or git branches, or
after `:restart`. A small third-party-style plugin (a clock, or an LSP
progress spinner) adds a segment without touching Neoplex's code.

---

## Phase E: Mac citizenship (M13)

Split into pieces you can ship separately. Some may already exist from
earlier milestones.

- **M13a. Menus and settings:** a menu bar that follows the Cmd-key policy
  from M3, and a settings pane for font, Option-as-Meta, renderer and the
  ext_* toggles.
- **M13b. Documents:** Open With, file associations, drag and drop, and a
  `neoplex` CLI launcher. ⌘Q with unsaved buffers runs `:confirm qa`.
- **M13c. Multiple windows:** following the decision in open-questions
  (#6, one nvim per window). ⌘N opens a window with a fresh nvim; menu
  actions go to the key window's session; each window saves its own
  frame; quitting asks every session. Plus a **Dock menu**
  (right-click the Dock icon) listing running servers, most recent
  first, with the ones that have a window checked: picking one focuses
  its window, or opens a new window attached to it (`--server`). The
  menu also has New Window. The workspace entries (recents, worktrees)
  come with M14.
- **M13d. Distribution:** signing, hardened runtime, notarization, and
  updates. *Set up the signing pipeline during Phase A or B*, so
  entitlement problems turn up early.
- **M13e. Accessibility:** the grid exposed as text to VoiceOver.

**Exit test:** Neoplex is your default editor for a week.

---

## Phase F: workspaces (M14)

### M14. Workspaces
**Goal:** open a folder or git worktree as a workspace with its own
long-lived nvim server, and get back to any of them from the Dock menu,
the switcher or the CLI. Draft design: [workspaces.md](workspaces.md).

**Scope**
- Servers Neoplex starts listen on a stable socket derived from the
  root directory (open-questions #16), so a workspace has one address.
- Discovery also asks each server for its cwd, and labels it by folder,
  repo and branch instead of socket name.
- Recent workspaces are remembered (root, socket, frame) and can be
  started again from the Dock menu or File › Open Recent.
- Git worktrees of a repo are listed as workspaces; New Worktree… runs
  `git worktree add` and opens it (open-questions #17).
- Opening a workspace that already has a window focuses it.
- `neoplex <dir>` opens or focuses the workspace for that directory.
- What closing a window and quitting do to servers (open-questions #18).

**Exit test:** two worktrees of the same repo open side by side in two
windows, each with its own server and branch. Quit Neoplex, reopen one
from the Dock menu: same server, same buffers, same window frame. A
terminal `nvim --server <socket> --remote-ui` attaches to the same
workspace.

