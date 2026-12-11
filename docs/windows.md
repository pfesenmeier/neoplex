# Proposal: Neoplex for Windows (WinUI 3, C#, WSL)

Status: **draft for discussion.** Nothing here is decided until it is
recorded in the open questions at the end (W1–W12). Work starts once the
Mac app has passed its Phase E gate (M13, "default editor for a week");
the prep in [Phase W0](#phase-w0-prep-on-the-mac-side) starts earlier,
because it is cheap now and expensive later.

## Goal

A native Windows client for Neovim with the same hard requirements as
the Mac app ([roadmap](roadmap.md#hard-requirements)): `:restart`,
`:connect` and `:detach` that always work, a native tab bar and server
switcher in the chrome, and a native status bar with a Lua API. It
should feel like a Windows app (Mica, snap layouts, jump lists, Explorer
integration), not a Mac app in a Windows frame.

One thing is new: **WSL is a first-class place to run nvim.** Most people
who edit code on Windows with Neovim run it in WSL, and today that means
a terminal. Neoplex for Windows should make "a window on an nvim in my
Ubuntu distro" as easy as "a window on nvim.exe", including `:restart`,
the server switcher, workspaces and the clipboard.

## Why C# and WinUI 3

The Mac app is Swift because AppKit and Metal are. The same reasoning
points to C# on Windows:

- **WinUI 3 (Windows App SDK)** is the current native UI stack: Mica and
  Acrylic backdrops, a custom title bar with snap layouts, XAML for the
  chrome (tabs, switcher, sidebar, settings), and `SwapChainPanel` for a
  GPU surface inside it. Its tooling, samples and docs assume C# (or
  C++/WinRT).
- **C#** has mature bindings for everything else needed: DirectWrite,
  Direct2D, Direct3D 11 and DXGI through Vortice.Windows, or Win2D for the
  simpler parts; `NamedPipeClientStream` and Unix domain sockets in the
  BCL; `System.IO.Pipelines` for the RPC reader.
- **The core logic is small.** `NeoplexCore` is about 4,000 lines of
  Swift (msgpack, RPC, redraw events, model, replay, key translation,
  process and server handling). Rewriting it is weeks, not months, and
  the replay fixtures make the rewrite checkable (see
  [Conformance](#conformance-one-spec-two-implementations)).

Considered and not recommended:

- **Swift on Windows with swift-winrt.** Shares `NeoplexCore` as is, but
  WinUI 3 from Swift is far off the beaten path: thin docs, few samples,
  and every XAML or DirectX problem becomes a binding problem too.
- **Swift core behind a C ABI, C# UI.** Shares the core, but the core is
  the cheap part, and the seam (snapshots crossing the ABI every frame,
  async RPC callbacks into .NET) costs more than the duplication saves.
- **A cross-platform UI (Avalonia, Electron, Tauri).** Not native, and
  against the point of the project.

The cost of two implementations is drift. The answer is to make the
protocol behavior a spec with shared fixtures, not a habit.

## Architecture

Same shape as the Mac app ([architecture.md](architecture.md)), same
invariants, with the platform pieces swapped.

```
Neoplex.Core       (net10.0 class library, no WinUI; builds and tests on Linux)
  MsgPack          own codec on MessagePackReader/Writer primitives, ext types
  Rpc              request/response/notification over any Stream
  Redraw           typed redraw events
  Model            grids by id, highlights, cursor, modes, options; snapshots
  Replay           recording format v2, read and write
  Input            KeyTranslator: Windows key events → nvim_input notation
  Nvim             NvimClient, NvimSession (restart/connect/detach),
                   clipboard provider, version check
  Hosts            where an nvim runs and how to reach it: Native, Wsl, Ssh
                   (see below); transports; discovery per host
  Chrome           palette math and anything else that is pure logic

Neoplex.Render     (Windows, no XAML)
  FontSet          guifont → DirectWrite faces, fallback (IDWriteFontFallback),
                   cell metrics snapped to device pixels
  Shaper           cell runs → glyph runs (IDWriteTextAnalyzer), cached
  BoxDrawing       same shapes as the Mac, as D2D geometry
  Frame            snapshot → ordered draw ops (port of FrameBuilder)
  D2DRenderer      reference backend: Direct2D + DirectWrite (like CoreText)
  D3DRenderer      GPU backend: D3D11 instanced quads + glyph atlas (like Metal)

Neoplex.App        (WinUI 3)
  Session          one NvimSession and one Model per window
  GridPanel        SwapChainPanel, composition swap chain, input, IME, pointer
  Chrome           title bar, tab bar, status bar, switcher, sidebar in XAML
  App              windows, settings, jump list, single-instance, CLI
```

Data flow is unchanged: RPC read loop → decode → apply on the model
thread → freeze a snapshot on `flush` → the renderer draws the newest
snapshot once per vblank (`CompositionTarget.Rendering` or a DXGI
frame-latency waitable object, not a timer).

### Hosts and transports

The Mac app has two transports (stdio child, socket). Windows needs a
small matrix, so the core gets an explicit **host** concept: every
address carries where it lives.

| Host | Start a server | Reach a running server | Discovery |
|------|----------------|------------------------|-----------|
| Native (`nvim.exe`) | `nvim --embed`, stdio pipes | named pipe `\\.\pipe\nvim.<pid>.0`, or `host:port` | `serverlist({info = true})`; without a server, enumerate `\\.\pipe\` for `nvim*` and probe |
| WSL distro | `wsl.exe -d <distro> --cd <dir> -- <login shell> -lc 'exec nvim --embed'` | **relay**: `wsl.exe -d <distro> -- nvim --clean --headless -l relay.lua <socket>` (stdio ↔ Unix socket) | `serverlist({info = true})`; without a server, run `discover.lua` headless in the distro |
| SSH | nvim's own `:connect ssh://` | the address the `connect` event gives | SSH hosts from `~/.ssh/config` (Windows OpenSSH) |

Addresses are written with their host, e.g. `wsl://Ubuntu/run/user/1000/nvim.4242.0`,
so a `restart` or `connect` event from a WSL server (which names a Linux
path) is routed back through that distro's relay automatically. Native
addresses stay bare, so they match what `:connect` prints.

## WSL in detail

WSL2 is a VM. A Unix socket inside it cannot be reached from Windows
(the AF_UNIX interop only ever worked on WSL1), and a TCP listener is
reachable but unauthenticated: any local process could drive your
editor. So:

- **Starting a server** goes through `wsl.exe` with stdio pipes, exactly
  like `--embed` on the Mac. `wsl.exe` carries stdin/stdout over the VM
  boundary. Run nvim under the user's login shell (as
  `LoginEnvironment` does on the Mac), so `PATH`, `mise`/`asdf` shims and
  `XDG_*` are right. Ask nvim to `--listen` on its default address so
  other clients and `:connect` find it.
- **Reaching a running server** (after `:restart`, `:connect`, the
  switcher, `--server`, a workspace) goes through a **relay**: a few
  lines of Lua run by stock nvim (`nvim -l`) in the distro, piping its
  stdin/stdout to the Unix socket with `vim.uv`. No `socat`, nothing to
  install, works on any distro that has nvim. The relay is just a
  transport: `NvimSession` sees a `Stream` either way.
- **TCP** (`nvim --listen 127.0.0.1:<port>` with WSL's localhost
  forwarding or mirrored networking) is available as an explicit opt-in
  for people who want it, never the default (open question W7).
- **Detach and reattach.** A detached server keeps the distro alive.
  `wsl --shutdown` or a Windows restart ends it; discovery just stops
  listing it. A dropped relay looks like a lost socket, and the "is the
  server still alive?" check (M4b's `:detach` vs crash rule) runs inside
  the distro through the relay's exit status or a second probe.
- **Clipboard comes for free.** Neoplex already installs a
  `g:clipboard` provider that calls back into the GUI
  (`ClipboardProvider`). Through the relay that is the Windows clipboard,
  so `"+y` in WSL just works, with no `win32yank`, `clip.exe` or OSC 52.
  Normalize CRLF on the way in.
- **Paths.** Opening `\\wsl.localhost\Ubuntu\home\me\x.rs` from Explorer
  picks the Ubuntu host and opens `/home/me/x.rs`. Opening `C:\src\x.rs`
  in a WSL window becomes `/mnt/c/src/x.rs` (translated in-process with
  the same rules as `wslpath`, not by spawning it), with a one-time note
  that files across the 9P boundary are slow for big repos.
- **Distros** come from `wsl.exe --list --quiet` (its output is UTF-16LE,
  a known trap) or the `Lxss` registry key. The switcher and sidebar
  group servers by host, then by repo.
- **First launch latency.** A cold `wsl.exe` can take a second or two to
  boot the VM. Show the window and its chrome at once with a quiet
  "Starting Ubuntu…" state, never a blank or frozen window.
- **Default host.** First run asks: "Run Neovim in Windows or in WSL
  (Ubuntu)?", remembered as the default, overridable per window
  (New Window ▸ Ubuntu) and per workspace.

The Lua that both apps send (the attach script, the clipboard provider,
the screen-layout query, the OSC status handler, discovery, and now the
relay) moves into shared files under `lua/` (see W0), so the Mac and
Windows apps inject the same, versioned code.

## Platform notes that change the design

- **Fractional scaling.** Windows runs at 125%, 150%, 175% as often as
  100% or 200%. Cell sizes must be snapped to whole device pixels, and
  the glyph atlas rasterized at the real scale. Pixel tests run at 1.0,
  1.25, 1.5 and 2.0. Per-monitor DPI v2; moving a window between monitors
  re-rasterizes and sends a new grid size if the cell count changes.
- **Text rendering.** ClearType needs an opaque background. Under a
  transparent or Mica window, glyphs must be grayscale-antialiased. Make
  it a deliberate setting: ClearType when the grid is opaque (the
  default), grayscale when the transparency slider is below 100%.
- **Keyboard.** There is no Cmd key, so the Mac's "⌘ belongs to the app,
  everything else to nvim" rule needs a Windows answer (open question
  W5). Recommended: every Ctrl and Alt chord goes to nvim; the app keeps a
  short list of Ctrl+Shift chords (new window, close window, switcher,
  text size, settings), all remappable. Alt is Meta by default. AltGr
  arrives as Ctrl+Alt and must be told apart from left Ctrl + left Alt by
  scan code, or European layouts break. Dead keys and Win+. (emoji panel)
  must work.
- **IME.** `SwapChainPanel` is not a text control, so CJK input needs
  explicit Text Services Framework work: `CoreTextEditContext` if the
  Windows App SDK supports it for desktop windows by then, otherwise TSF
  over COM. This is the largest unknown; spike it first (W3).
- **Title bar.** `ExtendsContentIntoTitleBar` with the tab bar in the
  caption area, `InputNonClientPointerSource` for drag regions, and
  Windows' own caption buttons (so snap layouts on hover keep working).
  This is where Rex's toolbar look meets Windows conventions; follow
  Windows for the window controls, Rex for everything inside.
- **Backdrops.** Rex's Glass maps to Mica Alt (or Desktop Acrylic when
  the transparency slider is below 100%); Classic maps to a solid fill.
  `ChromePalette`'s tinting math ports as is.

## Conformance: one spec, two implementations

The Mac app's replay fixtures are the cheapest guard against drift.

- Move `Tests/Fixtures/` to a shared `fixtures/` at the repo root. Each
  fixture is a recording (`.nvrec`), what nvim says is on screen
  (`.screen`) and the replayed model (`.snapshot`).
- Write down the recording format v2 and the snapshot text format in
  `docs/recording-format.md`. They are already de facto specs; make
  them real ones.
- The C# `ReplayFixtureTests` replay every shared recording and must
  produce **byte-identical** `.snapshot` files. A fixture recorded on
  either platform is a test on both.
- Key translation becomes a data table (`fixtures/keys.json`: key press →
  expected `nvim_input`), read by both test suites. The Windows table
  adds AltGr, dead keys and scan-code cases.
- `chrome-protocol.md` (M12) is the contract for `neoplex.nvim` on both
  platforms. The plugin is shared, and detects the platform only where it
  must.
- `Neoplex.Core` tests run in CI on Linux and Windows (`dotnet test`),
  next to the Swift core tests on Linux and macOS.

## Repository layout

One repo, so fixtures, Lua and docs are shared and a protocol change is
one commit across both apps.

```
Package.swift, Sources/, Tests/   Mac app, unchanged
windows/Neoplex.sln               Windows app
windows/src/Neoplex.Core/
windows/src/Neoplex.Render/
windows/src/Neoplex.App/
windows/tests/...
fixtures/                         shared recordings, snapshots, keys.json
lua/                              shared injected Lua, the relay, discovery
docs/                             shared; Windows-only notes in docs/windows/
```

## Roadmap

Milestones mirror the Mac ones, so "W7" is the Windows counterpart of
M7. By the time Windows work starts, the Mac has already found the hard
behavior, so most Windows milestones are ports with a known exit test,
not research. Same principles: correct first, every milestone
daily-drivable after Gate A, replay from day one.

Sizes are rough, for one person who knows the Mac code: S is days, M is
one or two weeks, L is several weeks.

### Phase W0: prep on the Mac side (now, alongside Mac work)

Cheap now, and each item keeps the Mac app honest too.

- Move fixtures to `fixtures/`; write `docs/recording-format.md`.
- Turn `KeyTranslatorTests`' table into `fixtures/keys.json`.
- Move injected Lua out of Swift string literals into `lua/`, loaded as
  resources (attach, clipboard, screen layout, discovery, open files).
- Keep `ChromePalette` and other pure logic free of AppKit, ideally in
  `NeoplexCore`.
- Add a Linux CI job for `NeoplexCore` (already listed as missing in
  [testing.md](testing.md)), so the "platform-neutral core" claim is
  checked.
- Record fixtures for M9–M12 behavior as those land (multigrid, ext_*,
  tabs), so the Windows port inherits them.

**Exit test:** the Mac test suite passes reading fixtures and key tables
from the shared locations, and no `.swift` file holds more than a line
of Lua.

### Phase WA: first usable build

**W1. Core in C# (M).** Msgpack, RPC, redraw events, model, replay,
`neoplex-replay` as a .NET tool. *Exit:* every shared fixture replays to
a byte-identical snapshot; msgpack fuzz tests pass; runs on Linux CI.

**W2. Draw the grid (M).** `nvim.exe --embed`, a WinUI 3 window, a
`SwapChainPanel`, and the Direct2D/DirectWrite reference renderer,
redrawing on flush. Finding nvim: `PATH`, then winget, Scoop and
Chocolatey locations; `--nvim` and `NEOPLEX_NVIM` override. *Exit:* a
file looks the same as nvim in Windows Terminal, cell for cell, at 100%
and 150%.

**W3. Keyboard, IME, clipboard (L).** Starts with the IME spike. Key
table from `fixtures/keys.json` plus the Windows cases; Alt as Meta;
AltGr; dead keys; the app-shortcut policy (W5); clipboard provider.
*Exit:* a day of real editing; Japanese and Chinese IME composition
inline at the cursor; `"+y` and `"+p` with CRLF content.

**W4. Cursor, resize, DPI (S).** Cursor shapes, live resize without
stale pixels, monitor moves between scales, open files from the command
line and drag and drop. *Exit:* the M4 exit test, plus dragging a window
between a 100% and a 150% monitor.

**W4b. Restart, connect, detach (M).** Named-pipe and TCP transports,
the host-qualified address model, `NvimSession` ported with its M4b
rules (retry the new socket, `nvim_chan_set`, keep the old frame until
the first flush, detach vs crash), and the minimal switcher. Check what
`:restart` and `:connect ssh://` do on `nvim.exe` (named pipes,
`stdpath('run')`) before porting assumptions. *Exit:* the M4b exit test
on `nvim.exe`.

> **Gate WA:** Neoplex is your Windows editor for a day, with nvim.exe.

### Phase WB: WSL

**W5. WSL host (L).** Distros, starting nvim under the login shell,
the Lua relay, host-qualified addresses, `restart`/`connect` routed back
through the relay, discovery per distro, path translation for Explorer
and drag and drop, the "Starting Ubuntu…" state, first-run host choice,
and the clipboard through WSL. Measure keystroke-to-flush latency
through the relay against `nvim.exe`; the budget is under 2 ms added at
the median. *Exit:* the M4b exit test against an nvim in Ubuntu;
`:restart` ten times there; `:detach`, close Neoplex, reopen from the
switcher, same session; `"+y` in WSL pastes into Notepad; a terminal
`nvim --server <socket> --remote-ui` inside the distro sees the same
session.

> **Gate WB:** a week of daily work in WSL without opening a terminal
> to run nvim.

### Phase WC: right, fast and pretty

**W6. Fonts, mouse and scrolling (M).** DirectWrite font lookup by
family and full name without silent substitution, fallback cascade,
synthesized bold and italic, ligatures, emoji in one cell, box drawing
shared with the Mac's shape tables; mouse modes, precision-touchpad
scrolling. *Exit:* the M5 and M6 exit tests.

**W7. Direct3D renderer (M).** D3D11 instanced quads with a glyph atlas,
rasterized with DirectWrite at the real DPI; composition swap chain with
premultiplied alpha; frame-latency waitable object. Pixel-diff against
the D2D reference at four scales with the Mac's thresholds; a
`neoplex-bench` port. Windows Terminal's Atlas engine is the reference
design to read first. *Exit:* the M7 exit test, plus no tearing or
stale pixels while resizing.

**W8. Window polish (M).** Mica Alt and Acrylic backdrops, the
transparency menu (with the ClearType/grayscale switch), title bar with
caption buttons, chrome palette, cursor animation, dark and light
following the system. *Exit:* side by side with the Mac screenshot, it is
clearly the same app, and clearly a Windows one.

### Phase WD: native UI

**W9–W12.** Multigrid, smooth scrolling, pane chrome, `ext_popupmenu`,
`ext_cmdline`, `ext_messages`, the tab bar in the title bar, the status
bar and `neoplex.nvim`. Each is a port of a finished Mac milestone with
the same exit test and the shared fixtures, so they go faster than the
Mac versions did. XAML does the chrome; the grid stays on the swap
chain. Sized L as a phase.

### Phase WE: Windows citizenship

**W13.** Split like M13:

- **W13a. Menus and settings:** a settings page in WinUI style; the
  same options as the Mac.
- **W13b. Documents and shell:** file associations, "Open with Neoplex"
  in Explorer's menu (including inside `\\wsl.localhost`), a `neoplex`
  command through an app execution alias, single instance with
  redirected activation.
- **W13c. Multiple windows and the jump list:** the taskbar jump list
  is the Dock menu: running servers (native and per distro), recents,
  New Window, New Window in a distro.
- **W13d. Distribution:** MSIX, signed (Azure Trusted Signing or an OV
  certificate), a winget manifest, updates through App Installer or
  Velopack (open question W9). Set up signing during Phase WA, as on the
  Mac.
- **W13e. Accessibility:** the grid exposed to Narrator through UI
  Automation's TextPattern.

**Exit:** Neoplex is your default Windows editor for a week.

### Phase WF: workspaces

**W14.** As [workspaces.md](workspaces.md), per host: stable socket
names inside each distro and as named pipes natively, worktrees found
by asking the server (the [vcs-cwd concept](design/vcs-cwd.md) already
prefers asking nvim, which makes it host-neutral), recents in the jump
list, the sidebar grouped by host then repo. *Exit:* the M14 exit test,
with one worktree native and one in WSL.

## Risks

| Risk | Why it matters | Mitigation |
|------|----------------|------------|
| IME on a custom-drawn surface in WinUI 3 | Without it, CJK users can't use the app | Spike first in W3; fall back to raw TSF over COM |
| Input latency in WinUI 3 | Editors are judged on it | Measure from W2 (key event → `nvim_input` → flush → present); keep the swap chain off the XAML layout path |
| Relay latency or reliability in WSL | Every keystroke crosses it | Measure in W5; TCP opt-in as an escape hatch |
| Behavior drift between the two apps | Two codebases fix the same bug differently | Shared fixtures, key tables, Lua and specs; a fixture per bug |
| `:restart`/`:connect` differences on `nvim.exe` | Hard requirement 1 | Verify on Windows nightly at the start of W4b; file upstream bugs early |
| Fractional DPI rendering | Blurry or uneven cells | Snap metrics; pixel tests at four scales |
| Maintenance load | Two native apps for one person | Port only once the Mac milestone is done; keep the Windows app a follower, not a co-lead |

## Open questions

| # | Question | Blocks | Recommendation |
|---|----------|--------|----------------|
| W1 | Minimum Windows version | W2 | Windows 11 22H2+. Windows 10 is out of support, and Mica and the title-bar APIs are Windows 11. |
| W2 | .NET version and AOT | W1 | .NET 10 (LTS). Try NativeAOT for startup time once W2 runs; keep it optional. |
| W3 | Own msgpack codec or MessagePack-CSharp? | W1 | Own codec on the library's low-level reader/writer, mirroring the Mac decision (#4) and keeping replay under our control. |
| W4 | Win2D or raw Direct2D for the reference renderer? | W2 | Vortice (raw D2D/DWrite), since W7 needs the same DirectWrite objects for the atlas; Win2D only if it saves real time in W2. |
| W5 | App shortcut policy without a Cmd key | W3 | All Ctrl and Alt chords to nvim; a short remappable Ctrl+Shift set for the app. |
| W6 | Default host on first run | W5 | Ask once; remember; per-window and per-workspace override. |
| W7 | Allow TCP to WSL servers? | W5 | Opt-in only, bound to 127.0.0.1, with a warning that it is unauthenticated. |
| W8 | Bundle `nvim.exe`? | W2, W13d | No, as on the Mac (#3): find it. Offer `winget install Neovim.Neovim` when it is missing. Never install nvim into a distro. |
| W9 | Packaging and updates | W13d | MSIX (needed for the modern Explorer menu and the execution alias) + winget; Velopack only if MSIX updates prove painful. |
| W10 | WSL1 support | W5 | Works through the same relay; test it, don't optimize for it. |
| W11 | One repo or two? | W0 | One repo (layout above). |
| W12 | Does the Windows app track the Mac app's versions? | W13d | Same protocol version for `neoplex.nvim` and the chrome protocol; independent app versions. |
