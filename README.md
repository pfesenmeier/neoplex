# neoplex

A native macOS client for Neovim (AppKit, with a Metal renderer and CoreText as its reference).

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
app; see [Testing](docs/testing.md#5-driving-the-gui).

The window draws the grid (M2) and takes keyboard input, IME and the
clipboard (M3), and resizes, draws nvim's cursor shapes and opens files
from Finder (M4). `:restart`, `:connect` and `:detach` keep the window
open (M4b); Server › Switch Server… (⇧⌘O) lists the servers `:connect`
knows, and `--server <addr>` attaches a window to a running server.
Option as Meta is off by default; turn it on under Neoplex › Option Key
as Meta.
`--compare` prints a `nvim --server … --remote-ui` command that attaches
Neovim's own TUI to the same session, so you can drive it from a terminal.
Against an older nvim, add `--allow-old-nvim`.
The grid is drawn with Metal (M7). View › Renderer switches to CoreText,
the reference it is compared against, and `--renderer` picks one for a
single run.

## Planning

- [Roadmap](docs/roadmap.md): the milestone stack, in phases with gates
- [Review of the draft](docs/review.md): evaluation of the v0 plan, with the original kept verbatim
- [Architecture](docs/architecture.md): packages, data flow, invariants
- [Testing](docs/testing.md): record/replay, compare mode, unit tests
- [Open questions](docs/open-questions.md): decisions the roadmap depends on
- [Proposal: Neoplex for Windows](docs/windows.md): WinUI 3, C# and WSL; the first slice is in [windows/](windows/README.md)
- [Hosts on Windows](docs/design/hosts.md): Windows and WSL side by side, `wsl://` addresses and the bridges between them
- [Workspaces (draft)](docs/workspaces.md): servers, folders and worktrees, and the Dock menu
- [Design touch point: Rex](docs/design/rex.md): the pane-chrome look we're aiming for
- [Concept: server sidebar](docs/design/sidebar.md): servers grouped by repo, with agent and build activity ([mockups](https://claude.ai/artifact/LECjU4jqFy6L4Dz2xB6dYQ))
- [Concept: program status over OSC](docs/design/osc-status.md): getting build and agent state from `:terminal` to Neoplex with stock Neovim
- [Concept: working directory and version control info](docs/design/vcs-cwd.md): cwd, repo, worktree and branch for every server
