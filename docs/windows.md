# Proposal: Neoplex for Windows (WinUI 3, C#, WSL)

Status: **draft for discussion.** Nothing here is decided until it is
recorded in the open questions at the end (WQ1–WQ15). Work starts once the
Mac app has passed its Phase E gate (M13, "default editor for a week");
the prep in [Phase W0](#phase-w0-prep-on-the-mac-side) starts earlier,
because it is cheap now and expensive later.

## Goal

A native Windows client for Neovim with the same hard requirements as
the Mac app ([roadmap](roadmap.md#hard-requirements)): `:restart`,
`:connect` and `:detach` that always work, a native tab bar and server
switcher in the chrome, and a native status bar with a Lua API. It
should feel like a Windows app (Mica, snap layouts, jump lists, Explorer
integration), not a Mac app in a Windows frame. The design touch point
is **Windows 11 Notepad** (see [Look and feel](#look-and-feel-windows-11-notepad)),
the way Rex is for the Mac. The **WinUI 3 Gallery** and Microsoft's
**Intelligent Terminal** are the aspirations beyond it (see
[Design aspirations](#design-aspirations-winui-3-gallery-and-intelligent-terminal)).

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

For reaching nvim in WSL, TCP and Hyper-V sockets were also considered;
see [WSL in detail](#wsl-in-detail).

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
| SSH | from a WSL server: nvim's own `:connect ssh://`; from `nvim.exe`: not supported by nvim (see [SSH](#ssh-for-wsl-and-for-remote-hosts)) | the address the `connect` event gives (inside the server that owns the tunnel) | SSH hosts from `~/.ssh/config` (Windows OpenSSH) |

Addresses are written with their host, e.g. `wsl://Ubuntu/run/user/1000/nvim.4242.0`,
so a `restart` or `connect` event from a WSL server (which names a Linux
path) is routed back through that distro's relay automatically. Native
addresses stay bare, so they match what `:connect` prints.

## WSL in detail

WSL2 is a VM, and nvim's own addresses inside it are Unix sockets, which
Windows cannot reach. Windows has AF_UNIX sockets, and on WSL1 a Windows
process could connect to a socket a Linux process made under `/mnt/c`,
but that interop never came to WSL2 (a long-standing open WSL issue),
and the `\\wsl.localhost\` share does not expose sockets either. The
ways across that do exist, and why the relay below is the default:

| Way across | Works natively? | Trade-off |
|------------|-----------------|---------------------|
| **TCP over localhost** (`nvim --listen 127.0.0.1:<port>`, reached through WSL's localhost forwarding or mirrored networking) | Yes | nvim's RPC has no authentication or token. A Unix socket sits in nvim's 0700 run directory, so only your user can connect; a loopback port is open to every local user and process. On a single-user machine that difference is modest (malware running as you can already do anything), but it is real on shared ones. The bigger problem is fit: `serverlist()`, bare `:connect`, the run-directory scan and probably the server `:restart` starts all use nvim's default Unix addresses, so TCP alone would leave the `restart` event pointing at an address Windows can't reach (to verify, below). |
| **Hyper-V sockets** (`AF_HYPERV` on Windows, `AF_VSOCK` in the VM), the channel `wsl.exe` and Docker Desktop use | Yes, at the platform level | nvim cannot listen on vsock, so a relay inside the distro is needed anyway. The Windows side also needs the VM's ID and a service GUID registered under HKLM, which needs admin rights. |
| **AF_UNIX interop** | WSL1 only | Not available on WSL2. |
| **SSH** to an `sshd` in the distro (over WSL's localhost forwarding), carrying `nvim --embed` or the relay | Yes, once `sshd` is set up | Authenticated, and the same path as a real remote host, but needs `sshd`, keys and a port in every distro, and cannot boot a stopped distro. See [SSH](#ssh-for-wsl-and-for-remote-hosts). |
| **Relay over `wsl.exe` stdio** | Yes | The default: it reuses a channel Windows already sets up and protects, needs no admin rights, ports or installs, and keeps nvim's own addresses working. The same pattern as the `npiperelay` ssh-agent bridges, in the other direction. |

So:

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
  for people who want it, never the default (open question WQ7). It only
  covers servers started that way; `:restart` and discovery still go
  through the relay unless the check below shows otherwise.
- **Verify first:** what `listen_addr` the `restart` event carries for a
  server started with `--listen 127.0.0.1:<port>` (the same TCP address,
  or a new default Unix socket), and the same for a server started with a
  custom Unix path. This decides how much of the TCP option is usable
  and how the relay routes restarts. It is the first task of W5.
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

### SSH, for WSL and for remote hosts

SSH into the distro is a reasonable alternative to the `wsl.exe` relay,
and worth designing for because the code is almost the same.

**Neovim's own `:connect ssh://` doesn't fit WSL.** Neovim 0.13's
`remote-ssh` (`:help remote-ssh`) needs `ControlMaster` multiplexing,
which Win32-OpenSSH lacks, so nvim says it is not supported from
`nvim.exe` at all. It also runs the remote nvim as
`NVIM_APPNAME=nvim-remote` and overwrites `~/.config/nvim-remote/` with a
copy of the *local* config. That is right for a server you visit, and
wrong for a distro where the user already keeps their real config.

**Neoplex running `ssh` itself does fit.** The relay design doesn't care
what launches it. The Wsl host starts processes through
`wsl.exe -d <distro> --`; an Ssh host would start the same commands
through `ssh -T -o BatchMode=yes <host> --`:

- start a server: `ssh … <login shell> -lc 'exec nvim --embed'`, stdio
  as now;
- reach a running one: `ssh … nvim --clean --headless -l relay.lua
  <socket>`, the same relay;
- discovery: `discover.lua` headless over the same channel.

One process per connection means no multiplexing is needed, so
Win32-OpenSSH works; the cost is a full handshake per connection (to
measure; it matters for the switcher's probes, which should reuse one
discovery run instead of one connection per server). WSL over SSH is
then just a host in `~/.ssh/config`, e.g. `Host ubuntu-wsl` →
`localhost:2222`, and needs no WSL-specific code.

| | `wsl.exe` relay | SSH |
|--|--|--|
| Setup in the distro | none | `openssh-server`, a port other than Windows' own `sshd` on 22, `ListenAddress 127.0.0.1` (with mirrored networking, `sshd` is otherwise on the LAN), a key in `authorized_keys`, and `sshd` started on boot (systemd) |
| Starting a stopped distro | yes, `wsl.exe` boots the VM | no: something must run `wsl.exe` first, and keep the distro alive (to verify: whether an `sshd` session alone stops WSL's idle shutdown) |
| Who can connect | your Windows user (it's your `wsl.exe`) | anyone with the key, on a port every local process can reach |
| Login environment | run the login shell explicitly | the same (`ssh host cmd` runs a non-login shell) |
| Latency and throughput | Hyper-V socket inside `wsl.exe` | TCP over the WSL network plus encryption; measure both in W5 |
| Reach beyond WSL | none | Linux VMs, servers, dev containers, Dev Box: the same code |
| Clipboard, paths, `:restart` routing | through the host-qualified address | the same, with `ssh://<host>/…` addresses |

**So:**

- **WSL default stays the `wsl.exe` relay:** zero setup and it can boot
  the distro. SSH needs both a running distro and a server inside it,
  which is exactly what first-run should not ask a WSL user to build.
- **Build the Ssh host as Neoplex-run `ssh` with the shared relay**, not
  as a wrapper around nvim's `:connect ssh://`. That gives `nvim.exe`
  users remote hosts at all, which nvim alone can't on Windows. A user
  who prefers SSH for a distro (e.g. they already run `sshd` there, or
  want one setup for WSL and their Linux box) points an SSH host at it;
  the app lists it next to the distro, with a note if both name the
  same distro.
- **`:connect ssh://` still works from a WSL server.** There `ssh` is
  Linux OpenSSH with `ControlMaster`, and the tunnel's local socket is in
  the distro, which the relay reaches. Neoplex doesn't intercept it; the
  `connect` event's address is routed back through the distro like any
  other.
- **Typed `:connect ssh://` on `nvim.exe`** fails in nvim with its own
  error. Whether Neoplex should catch the `connect` request and run it
  through its Ssh host instead is open question WQ15.

The Lua that both apps send (the attach script, the clipboard provider,
the screen-layout query, the OSC status handler, discovery, and now the
relay) moves into shared files under `lua/` (see W0), so the Mac and
Windows apps inject the same, versioned code.

## Look and feel: Windows 11 Notepad

On the Mac, Rex is the touch point ([design/rex.md](design/rex.md)). On
Windows it is **the Windows 11 Notepad app**: tabs in the title bar, a
Mica backdrop behind the chrome, an opaque editing surface, a one-line
status bar, and a full-page settings view. It is the editor every
Windows 11 user already knows, built with the same WinUI and Fluent
pieces Neoplex will use, so matching it costs little and makes Neoplex
look like it belongs.

What to take from it:

- **Title bar with tabs.** The tab strip sits in the title bar, on the
  Mica backdrop, with a **+** button after the last tab and Windows' own
  caption buttons on the right. The selected tab joins the content
  surface below it, as in Notepad (the WinUI `TabView` look). These are
  nvim's tabpages (M11, hard requirement 2). The vertical tab bar the
  hard requirement also asks for has no Notepad counterpart; style it as
  a Fluent pane on the left with the same tab items, like Edge's vertical
  tabs.
- **Menu bar row.** Under the tabs, Notepad's compact File, Edit, View
  menu bar, with a settings gear at the far right. Items run nvim
  commands (`:w`, `:e`, `<Cmd>…`) rather than doing anything themselves,
  and the row can be hidden (open question WQ13). The server switcher
  lives at the right end of this row, next to the gear, as a dropdown
  showing the current server and its host (hard requirement 3).
- **Editing surface.** The grid sits on an opaque layer above the Mica
  backdrop, with rounded top corners where it meets the tab strip, as
  Notepad's text area does. Only the chrome shows Mica. This also keeps
  ClearType available by default (see Text rendering below).
- **Status bar.** Notepad's single row at the bottom, small text in
  separated segments: position (Ln, Col), selection, zoom, line endings,
  encoding. In Neoplex the segments come from nvim and from the M12
  status bar protocol, so `neoplex.nvim` and user config fill the same
  slots Notepad uses for its fixed fields. Defaults that mirror Notepad's:
  `Ln 12, Col 4`, the mode, zoom (text size from ⌘+/⌘− on the Mac,
  Ctrl+Shift+= here), `fileformat` shown as `Windows (CRLF)` or
  `Unix (LF)`, and `fileencoding` as `UTF-8`.
- **Settings.** A full page inside the window, not a dialog, laid out
  like Notepad's: Fluent setting cards and expanders for app theme, font
  (family, style, size, with a live preview), backdrop, keyboard, and
  the WSL host. A back arrow returns to the editor.
- **Typography and controls.** Segoe UI Variable for the chrome, Fluent
  icons (Segoe Fluent Icons), WinUI's default control styles, rounded
  corners, and the system accent color for focus and selection in the
  chrome. No custom-drawn controls where a WinUI one exists.
- **Theme.** Notepad follows the system's light or dark mode. Neoplex
  picks light or dark chrome from nvim's `background`, so a dark
  colorscheme gets dark chrome; the "Follow system" choice in settings
  sets nvim's `background` instead. Tinting the chrome from the
  colorscheme (`ChromePalette`) stays available but is off by default,
  since Notepad's chrome is neutral.
- **Find and replace.** nvim's `/` and `:s` stay as they are. A
  Notepad-style find flyout (Ctrl+F in the menu) is a later option that
  types into nvim's cmdline, not a parallel search.

What not to take: Notepad's single-document model (Neoplex windows are
nvim servers with splits and buffers), and its formatting toolbar and
other features that duplicate what nvim does.

### Design aspirations: WinUI 3 Gallery and Intelligent Terminal

Notepad sets the baseline. Two other Microsoft apps show where it can go:

- **WinUI 3 Gallery** (Microsoft Store, source in
  `microsoft/WinUI-Gallery`) is the reference for every XAML control
  Neoplex uses: `TabView`, `MenuBar`, `NavigationView`, setting cards,
  `InfoBar`, `TeachingTip`, flyouts, the title bar, backdrops and
  theme resources. Take a control's look, states, spacing, animation and
  keyboard behavior from its Gallery page and sample code, not from
  memory or a screenshot. If Neoplex's chrome sits next to the Gallery
  and looks off, that is a bug. The Gallery's own pages (a left
  navigation pane, a full-page settings view, `InfoBar`s for status) are
  also a model for how settings and first-run look.
- **Intelligent Terminal** (Microsoft, an experimental open-source fork
  of Windows Terminal; 0.1 in June 2026, 0.3 at the end of 2026) is the
  newest Microsoft-built app in this space, and the closest relative
  Neoplex has on Windows: a WinUI chrome around a custom-drawn text grid
  (Windows Terminal's Atlas engine, also the W7 reference), and a
  docked pane next to the grid. Look at it for:
  - the **sidebar for tabs and agents** (0.3), as a model for Neoplex's
    vertical tab bar and the server/workspace sidebar (W11, W14);
  - the **docked side pane** that sits beside the grid without
    disturbing it, as a model for pane chrome and any future side panels;
  - **live status from the shell** through OSC 7501, to compare with
    Neoplex's OSC status handler and the M12 chrome protocol. If the
    escape sequence suits nvim, supporting the same one in `:terminal`
    buffers is cheap and lets one plugin feed both apps;
  - how it handles WSL, bash and Windows 10 (0.1.1), and how it
    installs next to Windows Terminal from the Store and winget.

  It is a preview and still changing, so record what is taken from it,
  with the version, in `docs/design/notepad.md`, and re-check it before
  W8 and W11.

What not to take from either: the Gallery is a catalogue, not an app
layout, and Intelligent Terminal's AI agent features are out of scope.

Before W8, capture Notepad the way Rex was captured: screenshots in
light and dark, and measurements of the title bar, tab, menu row and
status bar heights, paddings and corner radii at 100% and 150%, in
`docs/design/notepad.md`.

## Platform notes that change the design

- **Fractional scaling.** Windows runs at 125%, 150%, 175% as often as
  100% or 200%. Cell sizes must be snapped to whole device pixels, and
  the glyph atlas rasterized at the real scale. Pixel tests run at 1.0,
  1.25, 1.5 and 2.0. Per-monitor DPI v2; moving a window between monitors
  re-rasterizes and sends a new grid size if the cell count changes.
- **Text rendering.** ClearType needs an opaque background. Following
  Notepad, the grid is opaque by default and Mica shows only in the
  chrome, so ClearType is the default. If the transparency slider goes
  below 100%, glyphs switch to grayscale antialiasing.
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
  Laid out like Notepad's title bar (see Look and feel).
- **Backdrops.** Mica behind the chrome, as in Notepad, is the default;
  Mica Alt and a solid fill are options, and Desktop Acrylic is used
  when the transparency slider is below 100%. `ChromePalette`'s math
  ports as is, for the optional tint.

## ConPTY for `:terminal`

`:terminal` and `jobstart(…, {pty = true})` on Windows go through
ConPTY. Neovim's docs (`:help terminal-conpty`) say that the system
ConPTY (in `kernel32.dll`) mangles some VT sequences and can garble
`:terminal` output. They recommend a newer ConPTY from the Windows
Terminal project: put its `conpty.dll` and `OpenConsole.exe` next to
`nvim.exe`. Nvim loads `conpty.dll` if it finds one (with libuv's
`uv_dlopen`, so the normal DLL search order applies), else falls back to
the system ConPTY, and writes which one it used to `$NVIM_LOG_FILE`:
`Loaded new ConPTY from conpty.dll` or `Loaded system ConPTY from
kernel32.dll`.

A Neovim GUI is where people live in `:terminal`, so Neoplex should
handle this instead of leaving it to each user:

- **Where the files come from.** Microsoft's
  `Microsoft.Windows.Console.ConPTY` NuGet package carries `conpty.dll`
  and `OpenConsole.exe` per architecture (x64, arm64). Windows Terminal's
  release zips do not reliably include `conpty.dll`. Neoplex ships the
  package's files for its own architecture inside the MSIX, pinned to a
  version and updated with the app.
- **How nvim finds them.** "Next to `nvim.exe`" is often a directory
  Neoplex should not write to: winget's MSI installs into
  `Program Files` (admin), and Scoop replaces the version directory on
  every update. Because nvim loads the DLL by bare name, a directory on
  nvim's `PATH` also works. The default is to start native nvim with
  Neoplex's ConPTY directory prepended to its `PATH`, which changes no
  install and survives nvim updates. **Verify first** (W2): that
  `uv_dlopen` finds it there, that `conpty.dll` finds `OpenConsole.exe`
  next to itself rather than next to `nvim.exe`, and that loading
  works from inside an MSIX package's install directory. If the `PATH`
  route fails, the fallback is a one-click "Install a newer ConPTY next
  to nvim.exe" (elevating if needed), redone after nvim updates.
- **Not for servers Neoplex didn't start.** `:connect`, `--server` and the
  switcher attach to an nvim whose `PATH` is already set. For those,
  `:checkhealth neoplex` and the settings page report which ConPTY the
  server loaded and offer the install-next-to-`nvim.exe` route.
- **Checking which one loaded.** A health check starts `nvim --headless`
  with a temporary `NVIM_LOG_FILE`, opens a pty job and reads the log
  line above. Show the result in settings (Fluent setting card:
  "Terminal: ConPTY 1.24 (bundled)" or "System ConPTY: `:terminal`
  output may be garbled", with a fix button).
- **WSL is unaffected.** nvim in a distro uses Linux ptys. This applies
  only to the Native host.
- **Users can opt out**, e.g. to use their own `conpty.dll` next to
  `nvim.exe`, which wins because the application directory comes before
  `PATH` in the search order.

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
Chocolatey locations; `--nvim` and `NEOPLEX_NVIM` override. The
bundled ConPTY on nvim's `PATH`, with the checks from
[ConPTY for `:terminal`](#conpty-for-terminal). *Exit:* a file looks the
same as nvim in Windows Terminal, cell for cell, at 100% and 150%; the
nvim log says `Loaded new ConPTY from conpty.dll`, and a `:terminal`
running a TUI (e.g. `htop` over ssh, or `lazygit`) draws without
garbling.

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
`:restart` does on `nvim.exe` (named pipes, `stdpath('run')`) before
porting assumptions; `:connect ssh://` is not supported there by nvim
(Win32-OpenSSH has no `ControlMaster`), see
[SSH](#ssh-for-wsl-and-for-remote-hosts). *Exit:* the M4b exit test
on `nvim.exe`.

> **Gate WA:** Neoplex is your Windows editor for a day, with nvim.exe.

### Phase WB: WSL

**W5. WSL host (L).** First, the `restart` address check from
[WSL in detail](#wsl-in-detail). Then distros, starting nvim under the login shell,
the Lua relay, host-qualified addresses, `restart`/`connect` routed back
through the relay, discovery per distro, path translation for Explorer
and drag and drop, the "Starting Ubuntu…" state, first-run host choice,
and the clipboard through WSL. Measure keystroke-to-flush latency
through the relay against `nvim.exe`, and through SSH to the same distro
for comparison; the budget is under 2 ms added at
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

**W8. Window polish (M).** The Notepad look from
`docs/design/notepad.md`: Mica behind the title bar and menu row, the
opaque editing surface with its rounded top corners, the menu bar row
with the gear, the Notepad-style status bar with fixed default segments
(the pluggable version comes in W12), light and dark chrome from nvim's
`background`, the transparency option (with the ClearType/grayscale
switch), and cursor animation. *Exit:* side by side with Notepad at the
same size, scale and theme, the title bar, menu row, status bar and
surface match in height, spacing and color; a Windows user would take
it for an inbox app.

### Phase WD: native UI

**W9–W12.** Multigrid, smooth scrolling, pane chrome, `ext_popupmenu`,
`ext_cmdline`, `ext_messages`, the tab bar in the title bar (Notepad's
tabs, plus the vertical variant), the status bar in Notepad's style
with segments from `neoplex.nvim`, and pane chrome restyled with Fluent
tokens (Notepad has no splits, so Rex's pane ideas carry over in
Windows colors, corners and type). Each is a port of a finished Mac milestone with
the same exit test and the shared fixtures, so they go faster than the
Mac versions did. XAML does the chrome; the grid stays on the swap
chain. Sized L as a phase.

### Phase WE: Windows citizenship

**W13.** Split like M13:

- **W13a. Menus and settings:** the full-page settings view in
  Notepad's layout, with the same options as the Mac plus the WSL host;
  the menu bar row's full contents.
- **W13b. Documents and shell:** file associations, "Open with Neoplex"
  in Explorer's menu (including inside `\\wsl.localhost`), a `neoplex`
  command through an app execution alias, single instance with
  redirected activation.
- **W13c. Multiple windows and the jump list:** the taskbar jump list
  is the Dock menu: running servers (native and per distro), recents,
  New Window, New Window in a distro.
- **W13d. Distribution:** MSIX with the bundled ConPTY files, signed (Azure Trusted Signing or an OV
  certificate), a winget manifest, updates through App Installer or
  Velopack (open question WQ9). Set up signing during Phase WA, as on the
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

The **Ssh host** (Neoplex-run `ssh` with the shared relay, see
[SSH](#ssh-for-wsl-and-for-remote-hosts)) lands between W5 and W14,
once the WSL relay is solid: it is the same transport with another
launcher. *Exit:* the M4b exit test against a Linux host over SSH from a
window whose server is `nvim.exe`.

## Risks

| Risk | Why it matters | Mitigation |
|------|----------------|------------|
| IME on a custom-drawn surface in WinUI 3 | Without it, CJK users can't use the app | Spike first in W3; fall back to raw TSF over COM |
| Input latency in WinUI 3 | Editors are judged on it | Measure from W2 (key event → `nvim_input` → flush → present); keep the swap chain off the XAML layout path |
| Relay latency or reliability in WSL | Every keystroke crosses it | Measure in W5; TCP opt-in as an escape hatch |
| Behavior drift between the two apps | Two codebases fix the same bug differently | Shared fixtures, key tables, Lua and specs; a fixture per bug |
| `:restart`/`:connect` differences on `nvim.exe` | Hard requirement 1 | Verify on Windows nightly at the start of W4b; file upstream bugs early |
| Fractional DPI rendering | Blurry or uneven cells | Snap metrics; pixel tests at four scales |
| Old system ConPTY garbles `:terminal` | `:terminal` is a daily tool in a GUI | Ship a newer ConPTY and put it on nvim's `PATH`; health check and fix button in settings |
| Maintenance load | Two native apps for one person | Port only once the Mac milestone is done; keep the Windows app a follower, not a co-lead |

## Open questions

| # | Question | Blocks | Recommendation |
|---|----------|--------|----------------|
| WQ1 | Minimum Windows version | W2 | Windows 11 22H2+. Windows 10 is out of support, and Mica and the title-bar APIs are Windows 11. |
| WQ2 | .NET version and AOT | W1 | .NET 10 (LTS). Try NativeAOT for startup time once W2 runs; keep it optional. |
| WQ3 | Own msgpack codec or MessagePack-CSharp? | W1 | Own codec on the library's low-level reader/writer, mirroring the Mac decision (#4) and keeping replay under our control. |
| WQ4 | Win2D or raw Direct2D for the reference renderer? | W2 | Vortice (raw D2D/DWrite), since W7 needs the same DirectWrite objects for the atlas; Win2D only if it saves real time in W2. |
| WQ5 | App shortcut policy without a Cmd key | W3 | All Ctrl and Alt chords to nvim; a short remappable Ctrl+Shift set for the app. |
| WQ6 | Default host on first run | W5 | Ask once; remember; per-window and per-workspace override. |
| WQ7 | Allow TCP to WSL servers? | W5 | Opt-in only, bound to 127.0.0.1, with a note that any local user or process can connect. Settle after the `restart` address check at the start of W5: if `:restart` drops the TCP address, the option covers too little to be worth it. |
| WQ8 | Bundle `nvim.exe`? | W2, W13d | No, as on the Mac (#3): find it. Offer `winget install Neovim.Neovim` when it is missing. Never install nvim into a distro. |
| WQ9 | Packaging and updates | W13d | MSIX (needed for the modern Explorer menu and the execution alias) + winget; Velopack only if MSIX updates prove painful. |
| WQ10 | WSL1 support | W5 | Works through the same relay; test it, don't optimize for it. |
| WQ11 | One repo or two? | W0 | One repo (layout above). |
| WQ12 | Does the Windows app track the Mac app's versions? | W13d | Same protocol version for `neoplex.nvim` and the chrome protocol; independent app versions. |
| WQ13 | Show Notepad's menu bar row by default? | W8 | Yes, as Notepad does, with a View option to hide it. The server switcher and gear move into the title bar when it is hidden. |
| WQ14 | How does native nvim get a newer ConPTY? | W2 | Bundle `Microsoft.Windows.Console.ConPTY`'s files in the MSIX and prepend their directory to nvim's `PATH`; install next to `nvim.exe` only on request. Confirm the `PATH` route works before relying on it. |
| WQ15 | SSH: own Ssh host, and should Neoplex take over `:connect ssh://` on `nvim.exe`? | after W5 | Yes to an Ssh host run by Neoplex with the shared relay (WSL stays on the `wsl.exe` relay by default). Don't intercept `:connect ssh://` at first; the switcher and `--server ssh://…` use the Ssh host. Revisit if nvim adds Win32-OpenSSH support. |
