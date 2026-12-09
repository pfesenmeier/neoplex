# neoplex

A native macOS client for Neovim (AppKit, CoreText, then Metal).

The Rex look, applied to Neovim's own windows, not around them: every
split, float, tab, cmdline and status line a native Mac surface. See
[Positioning](docs/positioning.md) for how this differs from Neovim in
Ghostty or Rex.

## Build and run

Needs macOS 14+, Swift 6 and Neovim 0.13+.

```sh
swift build
.build/debug/Neoplex [--compare] [--record session.nvrec] [--log-events] [files...]
.build/debug/neoplex-replay session.nvrec   # print the redraw batches of a recording
scripts/test.sh                             # run the tests
```

Nothing is drawn yet (M2). `--compare` prints a `nvim --server … --remote-ui`
command that attaches Neovim's own TUI to the same session, so you can drive
it from a terminal. Against an older nvim, add `--allow-old-nvim`.

## Planning

- [Positioning](docs/positioning.md): why Neoplex over Neovim in Ghostty or Rex
- [Roadmap](docs/roadmap.md): the milestone stack, in phases with gates
- [Review of the draft](docs/review.md): evaluation of the v0 plan, with the original kept verbatim
- [Architecture](docs/architecture.md): packages, data flow, invariants
- [Testing](docs/testing.md): record/replay, compare mode, unit tests
- [Open questions](docs/open-questions.md): decisions the roadmap depends on
- [Design touch point: Rex](docs/design/rex.md): the pane-chrome look we're aiming for
