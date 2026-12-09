# Testing strategy

## 1. Record and replay (from M1)

- `--record <file>` appends every byte read from nvim's stdout, framed as
  `(timestamp, length, bytes)`. Also record outgoing input in the same file,
  marked by direction, so a bug can be reproduced end to end.
- `neoplex-replay <file>` (a CLI in `NeoplexCore`) feeds the bytes through
  decode → model and prints a **text snapshot** of every grid at each
  `flush`: characters, plus a compact highlight-id map.
- Rendering bugs become test cases: save the recording under
  `Tests/Fixtures/`, commit the expected snapshot, and the test fails if
  the model changes. These tests need no GUI and run on Linux CI.
- Once there are two backends (M7), recordings also produce **image
  snapshots** on macOS, so CoreText and Metal frames can be diffed.

## 2. Compare against the terminal (from M1)

Start the embedded nvim with `--listen <socket>`. Then, in any terminal:

```sh
nvim --server <socket> --remote-ui
```

That attaches Neovim's own TUI to **the same session**, so both UIs show
the same state as you type. `--compare` prints, or launches, this command
in Terminal.

Catch: with several UIs attached, Neovim uses the **smallest** grid size.
Make the terminal at least as large as the Neoplex window, or expect the
GUI grid to shrink while comparing.

## 3. Unit tests

Run them with `scripts/test.sh` (it passes extra arguments to `swift test`,
e.g. `scripts/test.sh --filter RPCTests`). With only the Command Line Tools
installed, plain `swift test` can't find the swift-testing macro plugin;
the script points the compiler at it.

`NvimIntegrationTests` run a real `nvim --embed` when one is on PATH: attach,
`:qa!`, `kill -9`, startup failure, the version check, unanswered requests,
and recording.

- msgpack: round-trips, plus fuzzing (truncated input, huge lengths,
  unknown ext types).
- Key translation: a table of `NSEvent` descriptions → expected
  `nvim_input` strings, covering escaping, modifiers, Option-as-Meta, and
  non-US layouts.
- `guifont` parsing.

## 4. Driving the GUI

macOS automation (accessibility, Claude's computer-use tools) targets apps
by bundle identifier, and a bare SwiftPM executable has none.
`scripts/bundle.sh` builds Neoplex and wraps it in `.build/Neoplex.app`
with the identifier `dev.neoplex.Neoplex` and an ad-hoc signature.

```sh
scripts/bundle.sh
open .build/Neoplex.app --stdout neoplex.log --stderr neoplex.log --args --allow-old-nvim
```

Arguments go after `--args`. `--stdout`/`--stderr` keep the redraw log,
which `open` would otherwise discard. Rebuild the bundle after each
`swift build`; it holds a copy of the binary, not a link.

Once launched, the app can be screenshotted, clicked, typed into and
driven through its menu in the background. To capture a window from the
shell instead, pass its CGWindowID to `screencapture -x -o -l <id>`.

## 5. Manual exit tests

Each milestone in [roadmap.md](roadmap.md) has an exit test. Record the
date and Neovim version when one passes, so later regressions are easier
to place.
