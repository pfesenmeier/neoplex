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

Each milestone has a **Goal**, **Scope**, **Exit test** and, where it
helps, **Watch out**. Background is in [review.md](review.md),
[architecture.md](architecture.md), [testing.md](testing.md) and
[open-questions.md](open-questions.md).

---

## Phase A: first usable build (M1–M4)

These four milestones are one unit. M1–M3 can't be daily-driven by
themselves. **Gate A:** after M4, edit real code in Neoplex for a full day.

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

**Exit test:** switching modes shows the right cursor. Dragging the window
corner quickly for ten seconds never garbles the grid.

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
- Bold, italic and bold-italic: use real faces where they exist,
  synthesized ones where they don't.
- Fallback through CoreText's cascade list. Wide characters and emoji
  follow **the grid's** width: clip or scale glyphs, and never move
  columns.
- Ligatures: shape runs of cells that share a highlight id, and break the
  run at the cursor.
- Layering: shaper → positioned glyph runs → renderer backend. M7 reuses
  the shaper unchanged.

**Exit test:** your own font with ligatures, a CJK file, an emoji-heavy
Markdown file, and `:set guifont=…` changed at runtime. All of them line up
with `--compare`.

### M6. Mouse and scrolling
**Goal:** the mouse works the way Neovim expects.

**Scope**
- `nvim_input_mouse` for click, drag, release and multi-click, with
  modifiers. The grid id is 0 for now.
- Trackpad and wheel: accumulate pixel deltas into whole-line `wheel`
  events, with momentum. Scrolling moves by lines; pixel-smooth
  scrolling waits for M9b.
- The pointer shape changes over separators and the statusline, where
  possible.

**Exit test:** select text, drag split borders, click in the statusline
and tabline, flick-scroll a long file. It should feel good, but it doesn't
have to be pixel-smooth.

---

## Phase C: make it fast and pretty (M7–M8)

### M7. Metal renderer
**Goal:** a GPU backend that produces the same frames as CoreText, faster.

**Before starting:** compare M2's frame-time baseline against a target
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

### M11. Tabs in the titlebar
**Scope:** `ext_tabline`. What the tabs show (tabpages or buffers) is in
[open-questions.md](open-questions.md). Disable native `NSWindow` tabbing.

**Exit test:** open, close, reorder and switch with the mouse and with
`gt`, `:tabnew`, `:tabclose`.

### M12. Native status bar
**Prerequisite:** a written protocol spec at `docs/statusline-protocol.md`.

**Scope:** a companion Lua plugin (`neoplex.nvim`) sends segments over
`rpcnotify`. The GUI draws them natively. The plugin sets `laststatus=0`
when the GUI is detected, through `g:neoplex` or the client info. Works
with both `laststatus=3` and per-window statuslines under multigrid.

**Exit test:** your real config, with lualine off when `g:neoplex` is set.
Nothing goes stale when switching windows, modes or git branches.

---

## Phase E: Mac citizenship (M13)

Split into pieces you can ship separately. Some may already exist from
earlier milestones.

- **M13a. Menus and settings:** a menu bar that follows the Cmd-key policy
  from M3, and a settings pane for font, Option-as-Meta, renderer and the
  ext_* toggles.
- **M13b. Documents:** Open With, file associations, drag and drop, and a
  `neoplex` CLI launcher. ⌘Q with unsaved buffers runs `:confirm qa`.
- **M13c. Multiple windows:** following the decision in open-questions.
- **M13d. Distribution:** signing, hardened runtime, notarization, and
  updates. *Set up the signing pipeline during Phase A or B*, so
  entitlement problems turn up early.
- **M13e. Accessibility:** the grid exposed as text to VoiceOver.

**Exit test:** Neoplex is your default editor for a week.
