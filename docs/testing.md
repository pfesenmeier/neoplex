# Testing strategy

## 1. Record and replay (from M1)

- `--record <file>` appends every byte read from nvim's stdout, framed as
  `(timestamp, length, bytes)`. Also record outgoing input in the same file,
  marked by direction, so a bug can be reproduced end to end.
- `neoplex-replay <file>` (a CLI in `NeoplexCore`) feeds the bytes through
  decode → model and prints a **text snapshot** of every grid after the
  last `flush` (`--every` for each flush, `--events` for the raw events):
  characters, plus a compact highlight-id map and the highlights in use.
- Rendering bugs become test cases: save the recording under
  `fixtures/replay/`, commit the expected snapshot, and the test fails if
  the model changes. These tests need no GUI. On Linux,
  `Package.swift` leaves out the macOS-only targets, so `swift test` runs
  just the core tests there; CI does this on every push
  (`.github/workflows/ci.yml`).
- `ReplayFixtureTests` holds the scenarios. `NEOPLEX_RECORD_FIXTURES=1
  scripts/test.sh --filter ReplayFixtureTests` records them again with the
  local nvim in one run. It saves the recording, what nvim says is on
  screen (`screenstring()`, the `.screen` file) and the replayed
  `.snapshot`, so the replayed model is checked against nvim and not only
  against itself. `NEOPLEX_UPDATE_SNAPSHOTS=1` rewrites only the
  `.snapshot` files from the existing recordings, for when the snapshot
  format or the model changes. Read the diff before committing.
- With two backends (M7), `MetalRendererTests` draws scenes and every
  recording with both, at 1x and 2x, and diffs the pixels. CoreText is
  the reference; more than 0.01% of pixels differing by more than 24 (of
  255) in any channel fails. On a failure the CoreText, Metal and diff
  images go to `.build/render-diffs/`; `NEOPLEX_SAVE_RENDERS=1` saves
  them for every scene. The images are not committed: CoreText's own
  output changes with the macOS version, so a stored image would go
  stale while the two backends still agree.

## 2. Compare against the terminal (from M1)

The embedded nvim listens on its default address (`v:servername`, under
nvim's run directory). `--compare` prints it. Then, in any terminal:

```sh
nvim --server <address> --remote-ui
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

`NvimSessionTests` cover M4b against a real server: `:restart` five times
with a split and a float (layout back, old server gone, a fresh full
redraw), `:restart!`, `:restart +qall!`, `:detach!` surviving a restart,
`:connect` to another server and back (with a second UI attached),
`:detach` then `--server`, `kill -9` on socket and restarted servers, a
failed attach offering the way back, the socket-dir scan, and a recording
that spans a restart. They need nvim 0.13 and skip on anything older, so
point `NEOPLEX_NVIM` at a nightly:

```sh
NEOPLEX_NVIM=~/.local/bin/nvim-nightly scripts/test.sh
```

- msgpack: round-trips, plus fuzzing (truncated input, huge lengths,
  unknown ext types).
- Grid model: `grid_line` repeats, omitted hl ids and wide-character
  halves, `grid_scroll` in both directions and in sub-regions, resize.
- CoreText backend (`NeoplexRenderTests`, macOS only): draws into a bitmap
  and checks pixels per cell: backgrounds, reverse, the cursor, wide
  characters and every underline style.
- Key translation (`KeyTranslatorTests`): a table of key presses →
  expected `nvim_input` strings, covering escaping, modifiers,
  Option-as-Meta, the Cmd shortcuts the app keeps, and non-US layouts.
  `KeyPress` describes an `NSEvent` without AppKit, so this runs anywhere.
- Clipboard (`NvimIntegrationTests.clipboardGoesThroughTheGUI`): `"+`
  yanks and pastes through the provider's requests, keeping the register
  type.
- `guifont` parsing and writing (`GuiFontTests`), ⌘+ ⌘− ⌘0 telling their
  own echoes from changes by the user, including echoes in frames that
  were never drawn (`TextSizeTests`), and fonts
  (`FontTests`, macOS only): finding fonts by family, PostScript or full
  name without CoreText's silent substitution, fallbacks, nvim's default
  list, synthesized bold and italic (Monaco has neither), `linespace`, and
  the shaper: glyphs in their cells, ligatures, emoji scaled into one cell,
  wide characters. The 0xProto contextual-alternates test skips when that
  font isn't installed. `BoxDrawingTests` check that every character in
  the drawn ranges has shapes, and that lines join across cells and across
  tall rows, in pixels.

## 4. Frame times

`swift run -c release neoplex-bench` times full-frame draws with both
backends: 80x24, a full-screen MacBook window with two splits, and a 5K
screen at 11pt with four splits, scrolling a line per frame the way nvim
does. `--scene N` runs one scene, `--metal-only` skips CoreText (for
`sample`), `--frames N` sets the count.

The app logs its own times every 300 frames, on quit and when the
backend changes: CPU per frame, and for Metal also the wait for a
drawable, the GPU time and the time from a snapshot arriving to its frame
being on screen.

## 5. Driving the GUI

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

## 6. Manual exit tests

Each milestone in [roadmap.md](roadmap.md) has an exit test. Record the
date and Neovim version when one passes, so later regressions are easier
to place.
