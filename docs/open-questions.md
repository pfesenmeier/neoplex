# Open questions

Decisions the roadmap depends on. Each one lists the milestone it blocks
and a recommendation. Once a question is decided, record the answer and
the date here.

| # | Question | Blocks | Recommendation |
|---|----------|--------|----------------|
| 1 | Minimum Neovim version | M1 | **Decided 2026-12-08: 0.13.0** (nightly `0.13.0-dev` counts). Enforced in `NvimVersion.minimum`; `--allow-old-nvim` overrides it for development. Check `:h news` for UI protocol changes, especially `ext_messages`. |
| 2 | Minimum macOS version | M1 (M7) | **Decided 2026-12-08: macOS 14**, for `NSView.displayLink`. |
| 3 | Bundle nvim or find it on PATH? | M1, M13d | **Decided 2026-12-08 for M1: PATH** (login-shell PATH, then Homebrew locations; `--nvim` or `NEOPLEX_NVIM` override). Find it on PATH first, using the login-shell environment. Add an optional bundled copy later. Bundling affects signing and entitlements. |
| 4 | Write a msgpack codec or use a library? | M1 | **Decided 2026-12-08: our own** (`NeoplexCore/MsgPack`). Write one. It's small, has no dependency, and you control it for replay. |
| 5 | Which Cmd shortcuts does the app keep? | M3 | ⌘Q ⌘W ⌘N ⌘H ⌘M ⌘, ⌘`. Everything else goes to nvim as `<D-…>`. |
| 6 | Multiple windows: one process per window, or one shared process? | M1 (shape), M13c | **Shape decided 2026-12-08: one process per window** (`Session` owns one `NvimClient`). One process per window. Simpler and isolated. One shared process (several UIs on one nvim) forces every window to the same grid size, which is wrong for a GUI. |
| 7 | Float border policy (should match Rex pane chrome) | M9 | Recommended default: (b). Rex's Float Pane gives a floating pane the same card look, which (b) matches best. **(a)** Leave borders as nvim draws them; only add a native shadow. **(b)** Native shadow and rounded clip around the float's grid; leave character borders. **(c)** On `win_float_pos`, query `nvim_win_get_config`; when `border` is set, draw it natively and strip the border cells. Fragile: Telescope-style plugins draw borders as text. |
| 8 | Tab bar: tabpages or buffers? | M11 | Tabpages, matching Neovim. A bufferline-style mode can come later. The bar itself must support top, bottom, left and right positions (hard requirement 2 in the roadmap). Default position: Top. |
| 9 | Chrome plugin protocol (status bar and tab overrides) | M11, M12 | Write `docs/chrome-protocol.md`: segment schema, tab override schema, click actions, update triggers and throttling, how the GUI is detected, and how state is resent after `:restart` / `:connect`. |
| 10 | Visual design / mockup | M8, M9c | Rex is the touch point ([design/rex.md](design/rex.md)). Its settings are now documented from the official docs; fill in the "still to capture" checklist (defaults, pixel sizes) before M8. |
| 11 | ext_messages and noice.nvim | M10c | Detect noice and leave messages alone while it's active. |
| 12 | Update mechanism | M13d | Sparkle. |
| 13 | Do multigrid (M9) before window polish (M8)? | M8 | Yes. Nearly every Rex setting (pane style, padding, active edge, inactive opacity, headers) is per pane, so it needs multigrid. Window material and color scheme are the only window-level parts. Metal (M7) can still come first. |
| 14 | Sessions that survive quitting the app (Rex-style client/server)? | M1 (shape), later | Rex for Mac runs a local Rex server and is a client of it; other clients connect over a Unix socket, SSH or Tailscale. Not for v1. Keep `Session` able to attach to an existing `--listen` socket so this stays possible. Update: M4b (`:restart`, `:connect`, `:detach`, `neoplex --server`) now requires socket attach in Phase A, which covers most of this. |
| 15 | Server switcher: where does the list come from when no server is connected? | M4b, M11 | `serverlist({info = true})` needs a running server to ask. Recommended: ask the current server when there is one; otherwise scan Neovim's socket directory and probe each socket for `pid` and `v:useractive`. Also decide whether the switcher may stop a server (with a confirm) or only connect and detach. |
| 16 | Live resize: same-frame reflow, and where the leftover fraction of a cell goes | M4 | Same-frame reflow with a bounded wait (about one frame, then fall back to the stale grid), as the one exception to invariant 4. For the leftover: keep it on the right and bottom by default and offer resize increments of one cell as a setting; balanced padding later, with pane padding (M9c). Decide after recording a mini.starter resize drag and measuring how long nvim takes to answer. |
