# Review of the draft roadmap (v0)

This file keeps the original draft as written, followed by an evaluation.
The revised plan that came out of this review is in [roadmap.md](roadmap.md).

## Verdict

The draft is good. Its shape is right: a stack of milestones you can each
daily-drive, correct rendering before pretty rendering, the grid model kept
apart from the view, and two debugging habits (record/replay and compare)
that will save more time than any single feature. Most of the changes below
add things the draft left out. A few reorder work so that late milestones
don't force rewrites of early ones.

The five changes that matter most:

1. **`grid_scroll` is missing from milestone 2.** Without it the grid
   corrupts the first time you scroll. `grid_clear` and `grid_cursor_goto`
   are missing too.
2. **Milestones 1–3 can't be daily-driven on their own.** You can't edit
   anything until keyboard input exists, and the window can't be resized
   until milestone 4. That's fine, but say so: milestones 1–4 together are
   the first usable build. Treat them as one phase with one gate.
3. **Make the core multigrid-ready from day one.** Store grids keyed by
   grid id in milestone 2, even though only grid 1 exists until milestone 9.
   Otherwise milestone 9 rewrites the model, mouse input and resizing.
4. **Separate shaping from drawing in milestone 5.** Then milestone 7
   (Metal) only replaces the backend. Otherwise ligatures, fallback and
   wide-character logic get written twice.
5. **Some "Mac citizenship" work has to come early.** The GUI app gets
   Finder's environment, not your shell's. Without the login-shell `PATH`,
   LSP servers, `git` and clipboard tools aren't found, which breaks
   daily-driving at milestone 1. Which Cmd shortcuts the app keeps and which
   go to Neovim has to be decided in milestone 3, not 13. Signing with the
   hardened runtime while spawning a child process is easier to find
   problems in early than late.

## By milestone

### 1. Talk to Neovim
- Correct as written. `nvim --embed` waits for `nvim_ui_attach` before
  it reads startup files, so attach right away or startup hangs.
- Add: `nvim_set_client_info`, so plugins can detect the GUI.
- Add: answer **requests** from Neovim, not just notifications. Any plugin
  that calls `rpcrequest()` on the UI channel blocks Neovim until you
  reply, even if the reply is an error.
- Add: decode msgpack ext types (Buffer, Window, Tabpage handles).
- Add: process lifecycle. Handle nvim exiting, crashing, or failing to
  start, a missing or too-old `nvim` binary, and stderr output.
- Add: read the login-shell environment (`$SHELL -l -c env`) before
  spawning nvim.
- Add: a redraw notification holds many events, and each event holds many
  argument tuples. Apply all of them to the model, but only render on
  `flush`.
- Choose: write your own msgpack codec or use a library. Writing one is
  about 300 lines and removes a dependency. Either way, fuzz it.

### 2. Draw the grid with plain CoreText
- **Missing:** `grid_scroll`, `grid_clear`, `grid_cursor_goto`,
  `grid_destroy`, `mode_change` (store it even before you draw it).
- `grid_line` cells: an omitted `hl_id` reuses the previous cell's id,
  `repeat` repeats the cell, and `""` marks the right half of a
  double-width character. All three cause bugs that are easy to miss.
- `hl_attr_define`: handle `reverse`, `special` (underline color), and
  every underline style (`underline`, `undercurl`, `underdouble`,
  `underdotted`, `underdashed`). `default_colors_set` means the whole grid
  must be redrawn.
- Test: "files open" works only through `nvim --embed file.swift`, because
  keyboard input doesn't exist yet. Make the app pass its command-line
  arguments through to nvim.
- Fix the window size until milestone 4 so nobody mistakes missing resize
  handling for a bug.

### 3. Keyboard input
- Escaping: `<` must be sent as `<lt>`, and `\` as `<Bslash>`. `|` is sent
  as `<Bar>` in key notation.
- Option key: by default it composes characters (Option-a gives "å").
  Add a setting for "Option as Meta", with left and right Option separate.
  Most terminal users expect `<M-…>`; non-US typists need composing.
- Cmd keys: decide now which shortcuts the app keeps (⌘Q, ⌘W, ⌘N, ⌘H, ⌘`,
  ⌘,) and which go to Neovim as `<D-…>`. Key equivalents go through
  `performKeyEquivalent`, not `keyDown`. Menus added in milestone 13 will
  take shortcuts unless this policy exists.
- `<C-…>` on non-US layouts: use the layout-independent key for the
  control chord.
- IME: Neovim has no preedit concept. The GUI draws marked text itself,
  over the grid at the cursor. `firstRect(forCharacterRange:)` needs the
  cursor's position in pixels, which depends on milestone 4. A plain
  version is fine here; refine it in milestone 4.
- **Add the clipboard here.** You can't daily-drive without it. Either rely
  on `pbcopy`/`pbpaste` (which needs the PATH fix), or set `g:clipboard`
  to `rpcrequest` calls handled by the GUI through `NSPasteboard`.

### 4. Cursor and resizing
- Also handle `mode_change`, `busy_start`/`busy_stop`, the blink timings
  (`blinkwait`, `blinkon`, `blinkoff`), `cell_percentage`, and the cursor's
  `attr_id` (0 means "reverse the cell").
- Resizing is asynchronous: you call `nvim_ui_try_resize`, then a
  `grid_resize` arrives later. The view has to draw correctly while the
  window and grid sizes differ: anchor the grid top-left and fill the
  leftover space with the default background. Debounce during live resize.

### 5. Fonts
- **The grid decides widths, not the font.** Neovim decides which
  characters take two cells (`ambiwidth`, `emoji`). Clip or scale glyphs
  to fit their cells. Never let a glyph advance move the column.
- `guifont` syntax: `Name:h14`, with `_` for spaces and commas between
  fallback fonts. Use CoreText's cascade list for missing glyphs.
- Ligatures: shape runs of cells that share a highlight id. Break the run
  at the cursor so the cursor never sits inside a ligature.
- Design the API as shaper → positioned glyph runs → backend, so the
  Metal renderer in milestone 7 reuses it.
- A font or `linespace` change alters the cell size, which changes the grid
  size. Call `nvim_ui_try_resize` again.

### 6. Mouse and scrolling
- `nvim_input_mouse` takes a grid id. Use 0 for now; it gets real ids in
  milestone 9.
- Scrolling through `nvim_input_mouse("wheel", …)` moves by **lines**.
  Pixel-smooth scrolling isn't possible until `win_viewport` in milestone
  9. In this milestone, accumulate trackpad deltas into whole lines, with
  momentum. That should feel good, not perfect.

### 7. Metal renderer
- **Measure before you swap.** Rendering cost depends on the number of
  visible cells, not the file's length, so a 50k-line file isn't a stress
  test. Better tests: hold `j` or `<C-d>`, redraw the full screen (`:e!`
  in a split-heavy layout), or use a 5K display with an 11pt font. Record
  frame times in milestone 2 so you have a baseline.
- CoreText with per-row caching may already reach 120Hz. Metal is still
  worth doing for pixel-smooth scrolling, the animated cursor and float
  shadows, but do it because you measured a need.
- `CADisplayLink` on macOS needs macOS 14 (`NSView.displayLink`). Set the
  minimum OS version now. Render at most once per vsync, using the latest
  flushed model, rather than once per flush.

### 8. Window polish
- "The mockup" doesn't exist in this repo yet. Add it, or a design doc,
  before this milestone. See [open-questions.md](open-questions.md).

### 9. Multigrid
- This is the riskiest milestone. It brings `win_pos`,
  `win_float_pos` (with `zindex`), `win_external_pos`, `win_hide`,
  `win_close`, `msg_set_pos`, `nvim_ui_try_resize_grid` and per-grid
  mouse input. A multigrid-ready model from milestone 2 makes this much
  smaller.
- **"The border policy from earlier" was never defined.** Neovim draws a
  float's border as characters inside the float's grid, and
  `win_float_pos` doesn't say whether a border exists. Telescope and
  similar plugins draw their own borders. Drawing native borders needs a
  policy; options are listed in [open-questions.md](open-questions.md).
- Pixel-smooth scrolling with `win_viewport` (`scroll_delta`) is a hard
  problem by itself. Consider splitting it into its own milestone (9b).

### 10. External UI elements
- Split this into 10a `ext_popupmenu`, 10b `ext_cmdline`, 10c
  `ext_messages`, each behind its own setting.
- **`ext_popupmenu` only affects the built-in completion menu**, plus
  the wildmenu when `ext_cmdline` is on. nvim-cmp and blink.cmp draw
  their own floats, so "test completion" won't exercise it if you use one
  of them. Test with `<C-x><C-o>` and with `:set wildoptions=pum`.
- `ext_messages` is still experimental and has changed between Neovim
  releases. Pin the Neovim version you support, and expect to keep this
  code up to date. It also enables related options such as `ext_cmdline`;
  check `:h ui-option` for your target version. Users of noice.nvim are
  already externalizing messages, so decide how the two coexist.

### 11. Tabs in the titlebar
- `tabline_update` sends tabpages **and** a buffer list. The test talks
  about "switching buffers", but tabs in Neovim are tabpages. Decide which
  one the titlebar shows (see open questions).
- Decide how this relates to native `NSWindow` tabbing, which should
  probably be disabled.

### 12. Native status bar
- Neovim has no `ext_statusline`. "The companion Lua plugin and its config
  object" need a written protocol: what the plugin sends (segments,
  highlight groups), when (which autocmds), and how (`rpcnotify` on the
  UI channel). Write it as a spec before you build.
- With multigrid, every window has a statusline. With `laststatus=3`
  there's only one. The design must cover both.

### 13. Mac citizenship
- Too big for one milestone, and some parts belong earlier:
  - PATH/environment → milestone 1.
  - Cmd-key ownership → milestone 3.
  - Opening files from the command line or Finder
    (`application(_:open:)`) → cheap; do it in phase A.
  - Signing, hardened runtime and notarization → set up the pipeline early
    (phase A or B). Bundling nvim versus finding it on PATH is a decision
    that affects entitlements.
  - ⌘Q with unsaved buffers → `applicationShouldTerminate` must go through
    Neovim (`:confirm qa`).
- Multiple windows: one nvim process per window, or one process with
  several attached UIs? This shapes the app's session object from
  milestone 1. Decide early, even if you build it late.

## On the two habits

Both are excellent. Make them infrastructure, not habits:

- **Record and replay** should exist from milestone 1. Record the raw
  msgpack bytes from nvim's stdout, with timestamps. Replay them into the
  grid model and compare text snapshots in unit tests. If the core package
  doesn't depend on AppKit, those tests also run on Linux CI.
- **Compare mode** has a clean implementation. Start the embedded nvim
  with `--listen <socket>`, then run `nvim --server <socket> --remote-ui`
  in a terminal. That attaches Neovim's own TUI to the **same** session,
  so both show the same state live. One catch: with several UIs attached,
  Neovim uses the smallest grid size. Details are in
  [testing.md](testing.md).

## Not in the draft at all

- Testing strategy beyond the two habits (see [testing.md](testing.md)).
- Threading model: RPC read loop off the main thread, model mutation,
  render snapshots. See [architecture.md](architecture.md).
- Minimum Neovim and macOS versions.
- Error surfaces: startup errors, crashes, a missing binary.
- Accessibility (VoiceOver). Late, but plan for it. Exposing the grid as
  text through `NSAccessibility` is possible.
- How the app gets updates (Sparkle or similar) once it's daily-driven.

---

## Original draft (v0, verbatim)

> Build it as a stack of milestones. Each one is usable on its own, so you
> can daily-drive it and decide when to move on. Get it correct first with
> simple drawing, and make it pretty second.
>
> 1. **Talk to Neovim.** Set up an AppKit app shell, spawn `nvim --embed`, write the msgpack-RPC layer, and call `nvim_ui_attach` with `ext_linegrid`. **Test:** the app logs redraw events, and `:q` quits it.
> 2. **Draw the grid with plain CoreText.** Handle `grid_resize`, `grid_line`, `hl_attr_define`, `default_colors_set` and `flush`. Keep grid state as a separate model from the view. **Test:** files open and your colorscheme looks right.
> 3. **Keyboard input.** Translate `keyDown` into `nvim_input` notation (`<C-w>`, `<D-s>`, Option keys) and add `NSTextInputClient` for dead keys and IME. **Test:** edit real code for a day, and try odd key combinations.
> 4. **Cursor and resizing.** Support `mode_info_set` cursor shapes, and call `nvim_ui_try_resize` when the window size changes. **Test:** modes look right, and resizing never garbles the grid.
> 5. **Fonts.** Handle `guifont` and `linespace` via `option_set`, bold and italic, wide characters and emoji, and ligatures through run shaping. **Test:** try your own font plus a CJK file.
> 6. **Mouse and scrolling.** Use `nvim_input_mouse` for clicks, drags and selection, and get the trackpad momentum to feel right. **Test:** select text, resize splits by dragging, and flick-scroll.
> 7. **Metal renderer.** Swap CoreText drawing for a glyph atlas and instanced quads, and pace frames with `CADisplayLink` at 120Hz. **Test:** compare it side by side with step 2, and check speed on a 50k-line file.
> 8. **Window polish.** Add the rounded window, drop shadow, transparent titlebar and animated cursor. **Test:** does it feel like the mockup?
> 9. **Multigrid.** Attach with `ext_multigrid` so each window gets its own grid. Draw floats with native borders and shadows using the border policy from earlier, and make scrolling pixel-smooth with `win_viewport`. **Test:** hover docs, Telescope and LSP floats.
> 10. **External UI elements.** Turn on `ext_popupmenu`, `ext_cmdline` and `ext_messages`. **Test:** completion, `:` commands and long error messages.
> 11. **Tabs in the titlebar.** Draw the `ext_tabline` tabs as native titlebar tabs. **Test:** open, close and switch buffers by mouse and by key.
> 12. **Native status bar.** Build it with the companion Lua plugin and its config object. **Test:** your real config, with lualine turned off when the GUI variable is set.
> 13. **Mac citizenship.** Add menus, Open With and file associations, drag and drop, multiple windows, a settings pane, signing and notarization. **Test:** use it as your default editor for a week.
>
> Two habits make the testing loop much faster:
>
> - **Record and replay:** Add a debug switch that dumps raw redraw events to a file. When you hit a rendering bug, the file becomes a replayable test case.
> - **Compare against the terminal:** Keep a `--compare` mode that runs the same session in terminal Neovim. That way "is this my bug or Neovim's?" takes seconds to answer.
