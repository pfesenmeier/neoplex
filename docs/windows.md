# Proposal: Neoplex for Windows (WinUI 3, C#, WSL containers)

Status: **draft for discussion.** Nothing here is decided until it is
recorded in the open questions at the end (WQ1–WQ21). Work starts once the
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

One thing is new: **a WSL container is a first-class place to run
nvim.** Most people who edit code on Windows with Neovim want a Linux
toolchain, and today that means a terminal. Neoplex for Windows should
make "a window on an nvim in my dev container" as easy as "a window on
nvim.exe", including `:restart`, `:detach`, the server switcher,
workspaces and the clipboard. WSL distros are not a host: see
[WSL containers in detail](#wsl-containers-in-detail) for why.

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

For running nvim on Linux, WSL distros, SSH into a container and Docker
or Podman were also considered; see
[WSL containers in detail](#wsl-containers-in-detail) and
[wslc.md](wslc.md#alternatives-considered).

The cost of two implementations is drift. The answer is to make the
protocol behavior a spec with shared fixtures, not a habit.

## Architecture

Same shape as the Mac app ([architecture.md](architecture.md)), same
invariants, with the platform pieces swapped.

```
Neoplex.Core       (net11.0 class library, no WinUI; builds and tests on Linux)
  MsgPack          own codec on MessagePackReader/Writer primitives, ext types
  Rpc              request/response/notification over any Stream
  Redraw           typed redraw events
  Model            grids by id, highlights, cursor, modes, options; snapshots
  Replay           recording format v2, read and write
  Input            KeyTranslator: Windows key events → nvim_input notation
  Nvim             NvimClient, NvimSession (restart/connect/detach),
                   clipboard provider, version check
  Hosts            where an nvim runs and how to reach it: Native, Container, Ssh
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
| WSL container | `wslc exec -i <container> nvim --embed --listen 0.0.0.0:<published port>` | `127.0.0.1:<port>`, plain TCP through the container's published port; a Unix socket only through the **relay**: `wslc exec -i <container> nvim --clean --headless` running `relay.lua` (stdio ↔ Unix socket) | `serverlist({info = true})`; without a server, probe the container's published ports |
| SSH | from a container server: nvim's own `:connect ssh://`; from `nvim.exe`: not supported by nvim (see [SSH](#ssh-for-remote-hosts)) | the address the `connect` event gives (inside the server that owns the tunnel) | SSH hosts from `~/.ssh/config` (Windows OpenSSH) |

Native addresses and container servers' TCP addresses stay bare, so they
match what `:connect` prints and any client can use them. Only a Unix
socket inside a container needs its host written in, e.g.
`wslc://neoplex-dev/tmp/run-dev/nvim.4242.0`, so a `restart` or `connect`
event that names one is routed through that container's relay.

## WSL containers in detail

Linux-side nvim runs in a **WSL container** (`wslc`, generally available
since 2026-09-29), not in a WSL distro. The exploration, its tests (C1–C7)
and the measurements behind each point below are in [wslc.md](wslc.md).

Why a container and not a distro: a distro is a poor home for servers
that outlive the UI. WSL stops a distro about 15 s after its last
`wsl.exe`-started process ends, and a detached nvim doesn't count
(checked 2026-12-12), so `:detach` would only work while something else
holds the distro. A container is made to stay up: it is named, keeps its
data in volumes, is built from a `Containerfile`, and a running container
keeps its session up with no client attached (C1). Supporting distros as
well would mean a login-shell probe, path translation for `/mnt/c` and
`\\wsl.localhost`, and keep-alive workarounds, all for a host that can't
keep a detached server. Neoplex supports containers only.

**The user owns the container.** Neoplex documents a setup (a
`Containerfile`, two volumes, `wslc run -d --name neoplex-dev --restart
always -p 127.0.0.1:7700-7709:7700-7709 …`, see
[The shape](wslc.md#the-shape)) but never creates, builds
or removes a container. Neoplex is only a client.

So:

- **Starting a server** is `wslc exec -i <container> nvim --embed`, stdio
  pipes, exactly like `--embed` on the Mac. `wslc exec -i` is a clean
  byte pipe both ways (C2). The environment is the image's (`USER`,
  `ENV`), so there is no login shell to ask. Code: `Wslc` and
  `NvimClient.Options.Container`; the app takes `--container <name>`.
- **TCP by default (decided 2026-12-12, WQ7).** The container is created
  with a range of ports published on Windows' loopback under the same
  numbers (`-p 127.0.0.1:7700-7709:7700-7709`). Neoplex reads them from
  `wslc container inspect`, picks one no nvim answers on, and starts
  nvim with `--listen 0.0.0.0:<port>` plus `--cmd "call serverstart()"`
  (its default Unix socket too, for clients inside the container). Its
  address on Windows is `127.0.0.1:<port>`, so every client can reach it,
  nvim.exe's own `:connect` included, and no relay or custom address is
  involved. Checked 2026-12-12 on WSL 3.0.5:
  - nvim must listen on `0.0.0.0`: the forward arrives on the
    container's own interface, so a server on `127.0.0.1` inside gets
    nothing. nvim reports `0.0.0.0:<port>`, which Neoplex reads as
    `127.0.0.1:<port>`.
  - Host networking (`--network host`) isn't supported by `wslc`, and
    ports can only be published when the container is created.
  - With nothing listening, the forward still accepts on Windows and
    then drops the connection. So detach vs crash is told by sending
    `nvim_get_mode` and waiting for an answer, not by connecting.
  - A loopback port is open to every local user and process, unlike a
    Unix socket in a 0700 directory. On a single-user machine that adds
    nothing against code running as you; it matters on shared machines.
  - Two windows starting at the same moment can pick the same port; the
    second nvim then fails to listen and says so.
- **The relay is the fallback**, for a container that publishes no ports
  (Neoplex says so on stderr) and for servers someone else started on a
  Unix socket: a few lines of Lua run by the container's stock nvim
  (`nvim --clean --headless`, the script passed on the command line),
  piping its stdin/stdout to the Unix socket with `vim.uv`, over
  `wslc exec -i`. No `socat`, nothing to install. `NvimSession` sees a
  `Stream` either way. Code: `WslcRelay`, `ProcessStream`. Such a socket
  is written `wslc://<container>/<socket>`, which only Neoplex
  understands: nvim.exe's `:connect` checks the address itself (`E6102`).
  Neoplex creates `$XDG_RUNTIME_DIR` (`mkdir -p -m 700`) before the first
  start, since nothing in a container does and the socket needs it (C5).
- **`:restart`** carries whatever address the old server listened on
  (checked 2026-12-12, nvim 0.13.0): a server started with
  `--listen 0.0.0.0:<port>` comes back on the same port, so a TCP server
  stays TCP. An `--embed` server without `--listen` comes back on a new
  default socket, `$XDG_RUNTIME_DIR/nvim.<newpid>.0`, reached through the
  relay. A loopback address from a container server is that container's
  own port, so Neoplex keeps knowing which container the server is in.
- **Detach and reattach.** A detached server lives as long as the
  container. A process outlives a killed `wslc.exe` client (C2), and a
  running container keeps the session up (C1). An `exec` client may keep
  the Windows end of stdout open while nvim runs, so a `:detach` of an
  embedded server is told by the `neoplex.detached` notice from
  `attach.lua`, and Neoplex ends the connection itself. Over TCP a server
  that still answers was detached; through the relay, the relay's exit
  status says whether the socket still listens.
- **Reboot and log-off end every server.** The containers and their
  volumes stay; `--restart always` containers come back once a `wslc`
  call starts the session again (C7). Neoplex handles a stopped
  container: it shows "Starting <container>…", runs `wslc container
  start`, then connects. The first call after a reboot pays for the
  session's boot (about 3.5 s).
- **Clipboard comes for free.** Neoplex already installs a
  `g:clipboard` provider that calls back into the GUI
  (`ClipboardProvider`). Through `wslc exec` that is the Windows
  clipboard, so `"+y` in the container just works, with no `win32yank`,
  `clip.exe` or OSC 52. Normalize CRLF on the way in.
- **Paths.** Projects live in a named volume (`/src`), which Windows
  can't see: there is no `\\wsl.localhost` equivalent. A Windows folder
  bind-mounted in is about 300 times slower for `git status` (C6), so
  Neoplex doesn't translate Windows paths. Container paths are passed as
  they are; a Windows path (Explorer, drag and drop) is dropped with a
  message.
- **First launch latency.** A bare `wslc exec` takes about 200 ms; an
  attach over it about 240 ms (C3). Show the window and its chrome at
  once with a quiet "Starting neoplex-dev…" state, never a blank or
  frozen window.
- **Default host.** First run asks: "Run Neovim in Windows or in a WSL
  container?", remembered as the default, overridable per window
  (New Window ▸ neoplex-dev) and per workspace. Enterprises can turn WSL
  containers off through Intune, so the Native host stays the default.

### SSH, for remote hosts

**Neovim's own `:connect ssh://` doesn't work from `nvim.exe`.** Neovim
0.13's `remote-ssh` (`:help remote-ssh`) needs `ControlMaster`
multiplexing, which Win32-OpenSSH lacks, so nvim says it is not supported
from `nvim.exe` at all. It also runs the remote nvim as
`NVIM_APPNAME=nvim-remote` and overwrites `~/.config/nvim-remote/` with a
copy of the *local* config, which is right for a server you visit and
wrong for a machine where the user keeps their real config.

**Neoplex running `ssh` itself does fit.** The relay design doesn't care
what launches it. The container host starts processes through
`wslc exec -i <container>`; an Ssh host would start the same commands
through `ssh -T -o BatchMode=yes <host> --`:

- start a server: `ssh … <login shell> -lc 'exec nvim --embed'`, stdio
  as now;
- reach a running one: `ssh … nvim --clean --headless` with the relay;
- discovery: `discover.lua` headless over the same channel.

One process per connection means no multiplexing is needed, so
Win32-OpenSSH works; the cost is a full handshake per connection (to
measure; it matters for the switcher's probes, which should reuse one
discovery run instead of one connection per server). Other ssh builds
don't fix this: Cygwin's OpenSSH can't multiplex (Cygwin has no fd
passing), MSYS2's multiplexes only commands, and Lima, Emacs TRAMP and
git-repo all turn `ControlMaster` off on Windows. An in-process SSH
library (SSH.NET) does fix it: one connection carries many exec
channels, so the relay and discovery share one handshake. SSH.NET has
no Unix-socket forwarding (`direct-streamlocal`), which the relay makes
unnecessary; libssh2 has it if it is ever needed.

**So:**

- **Build the Ssh host as Neoplex-run `ssh` with the shared relay**, not
  as a wrapper around nvim's `:connect ssh://`. That gives `nvim.exe`
  users remote hosts at all, which nvim alone can't on Windows.
- **`:connect ssh://` still works from a container server.** There `ssh`
  is Linux OpenSSH with `ControlMaster`, and the tunnel's local socket is
  in the container, which the relay reaches. Neoplex doesn't intercept
  it; the `connect` event's address is routed back through the container
  like any other.
- **Typed `:connect ssh://` on `nvim.exe`** fails in nvim with its own
  error. Whether Neoplex should catch the `connect` request and run it
  through its Ssh host instead is open question WQ15.

The Lua that both apps send (the attach script, the clipboard provider,
the screen-layout query, the OSC status handler, discovery, and now the
relay) moves into shared files under `Sources/NeoplexCore/Lua/` (see W0), so the Mac and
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

- **Server sidebar.** A collapsible pane on the left, on the Mica
  backdrop, lists the window's servers, grouped by repo as in the
  [sidebar concept](design/sidebar.md) (changed 2026-12-14 from
  title-bar tabs, WQ22). **Each row is a connected nvim server**,
  labelled with its worktree or workspace and its ref, under a header
  with the repo and its host (local, a container, later SSH). The title
  bar holds a button that shows or hides the sidebar (also Ctrl+Shift+S),
  a **+** button, the window title, and Windows' own caption buttons on
  the right. **+** opens the server switcher as a menu (hard requirement
  3): connect to a server from discovery or an SSH host, or create a new
  one, locally or in a container. A row's **X** disconnects: it detaches
  from a server the window didn't start, and for one it started asks
  Detach or Quit, with Detach the default. `:connect` inside a server
  moves that row to the new server and reopens the old one in a row of
  its own, so both stay connected. If the new server already had a row,
  the moved row takes its place (that row detaches, and its ownership
  for Quit passes to the moved row). If the old server is gone by then,
  its row closes without a message. `:restart` keeps the row.
- **Tabpage bar on top.** nvim's tabpages (M11, hard requirement 2) are
  a horizontal tab strip (WinUI `TabView`) along the top of the editing
  surface, under the title bar, showing the tabpages of the selected
  server (decided 2026-12-14). The left side belongs to the server
  sidebar.
- **Menu bar row.** Under the tabs, Notepad's compact File, Edit, View
  menu bar, with a settings gear at the far right. Items run nvim
  commands (`:w`, `:e`, `<Cmd>…`) rather than doing anything themselves,
  and the row can be hidden (open question WQ13).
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
  the container host. A back arrow returns to the editor.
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
other features that duplicate what nvim does. Its formatted Markdown
view was the one exception, and it is now not planned (see
[Not planned: web views](#not-planned-web-views)).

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
    server/workspace sidebar (W8, W14);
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
- **Title bar.** `ExtendsContentIntoTitleBar` with the server tabs in the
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
- **Containers are unaffected.** nvim in a container uses Linux ptys. This applies
  only to the Native host.
- **Users can opt out**, e.g. to use their own `conpty.dll` next to
  `nvim.exe`, which wins because the application directory comes before
  `PATH` in the search order.

## Conformance: one spec, two implementations

The Mac app's replay fixtures are the cheapest guard against drift.

- `fixtures/replay/` at the repo root holds the shared recordings. Each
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
windows/Neoplex.slnx              Windows app
windows/src/Neoplex.Core/
windows/src/Neoplex.Render/
windows/src/Neoplex.App/
windows/tests/...
fixtures/                         shared recordings, snapshots, keys.json
Sources/NeoplexCore/Lua/          shared injected Lua, the relay, discovery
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

Status (2026-12-12): done except the last item, and the Mac half of the
exit test, which needs a run of `scripts/test.sh` on a Mac.

- Done: fixtures moved to `fixtures/replay/`; formats written down in
  [recording-format.md](recording-format.md).
- Done: `KeyTranslatorTests`' table is `fixtures/keys.json`, with Mac
  and Windows sections.
- Done: injected Lua moved out of Swift string literals into
  `Sources/NeoplexCore/Lua/` (SwiftPM only takes resources from inside
  the target), loaded as resources by the Mac app and embedded by
  `Neoplex.Core` (attach, clipboard, screen layout, discovery, open files).
- Done: `ChromePalette` moved to `NeoplexCore`.
- Done: CI (`.github/workflows/ci.yml`) runs the Swift core tests on
  Linux and the C# core tests on Linux and Windows. Getting there fixed
  `LoginEnvironment` to build on Linux; four tests of Mac-only behavior
  skip there.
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
same as nvim in Windows Terminal, cell for cell, at 100% and 150%; a
pty job runs the bundled `OpenConsole.exe` (release nvim builds don't
write the `Loaded new ConPTY` line to `NVIM_LOG_FILE`, so `ConPtyTests`
looks for the process instead), and a `:terminal` running a TUI (e.g.
`htop` over ssh, or `lazygit`) draws without garbling.

Status (2026-12-12): ConPTY and `guifont` done. Still to check by eye:
the Windows Terminal comparison at both scales, and a TUI in
`:terminal`.

**W3. Keyboard, IME, clipboard (L).** Starts with the IME spike. Key
table from `fixtures/keys.json` plus the Windows cases; Alt as Meta;
AltGr; dead keys; the app-shortcut policy (W5); clipboard provider.
*Exit:* a day of real editing; Japanese and Chinese IME composition
inline at the cursor; `"+y` and `"+p` with CRLF content.

Status (2026-12-12): first pass in, not yet tried by hand.
- IME spike: the Windows App SDK has no `CoreTextEditContext` for
  desktop windows (`CoreTextServicesManager` needs a `CoreWindow`), so
  text input goes through an invisible WinUI `TextBox` kept at nvim's
  cursor. It gets TSF, dead keys, AltGr and Win+. for free; while an IME
  composes it becomes visible in the grid's font and colors, so the
  composition is inline and the candidate window opens at the cursor.
  Chords and named keys are still taken in `PreviewKeyDown`; keys go to
  the IME while it composes. Raw TSF over COM stays the fallback if this
  falls short with real IMEs.
- App shortcuts (WQ5): `AppShortcuts` in Neoplex.Core. Ctrl+Shift+N new
  window, Ctrl+Shift+W and Alt+F4 close (through `:confirm qa`, as does
  the close button; since W4b, a window detaches instead from a server it
  didn't start), Ctrl+Shift+O switcher (W4b; Ctrl+Shift+W and O were
  removed in W8 until tab shortcuts are designed), Ctrl+Shift+= / - / 0 text
  size, Ctrl+Shift+, settings, Ctrl+Shift+S hides or shows the server sidebar, Ctrl+Shift+F hides or shows the sidebar and
  title bar. Text size and settings are reserved but do nothing until W6
  and W8. Not yet remappable from settings.
- Clipboard: `ClipboardProvider` in Neoplex.Core, Win32 clipboard in the
  app, CRLF on copy, either ending on paste, register type kept in a
  private format. With no Neoplex attached, `clipboard.lua` falls back
  to PowerShell's `Set-Clipboard` / `Get-Clipboard` on Windows.
- Still to do: the exit test by hand, including Japanese and Chinese IMEs
  (neither is installed on the dev machine yet).

**W4. Cursor, resize, DPI (S).** Cursor shapes, live resize without
stale pixels, monitor moves between scales, open files from the command
line and drag and drop. *Exit:* the M4 exit test, plus dragging a window
between a 100% and a 150% monitor.

Status (2026-12-12): first pass in, not yet tried by hand.
- Cursor: shapes were in from W2. Now it blinks with guicursor's
  timings, only in the focused window, starting over whenever it moves
  or changes style; nothing is drawn between `busy_start` and
  `busy_stop`.
- Resize: `nvim_ui_try_resize` at most every 50ms during a live resize
  and once more when it stops, as on the Mac. The old grid stays
  anchored top-left on nvim's background until `grid_resize` arrives.
- DPI: the cell height, baseline, line thickness and every column and
  row edge are snapped to whole device pixels at the window's
  `RasterizationScale`; the cell width stays the font's advance so text
  runs still match their cells. Moving to a monitor with another scale
  re-measures the cell and sends a new grid size if the count changed.
- Files: command-line files go to nvim as arguments, as before. Dropped
  files and folders are opened with `NvimClient.Open`, the Mac's
  `open.lua` (`:drop`); drops before nvim attaches are queued.
  Opening files in an already-running Neoplex waits for single
  instance (W13b).
- Still to do: the exit test by hand, including the fast ten-second
  corner drag, a drag between a 100% and a 150% monitor, and drag and
  drop from Explorer.

**W4b. Restart, connect, detach (M).** Named-pipe and TCP transports,
the host-qualified address model, `NvimSession` ported with its M4b
rules (retry the new socket, `nvim_chan_set`, keep the old frame until
the first flush, detach vs crash), and the minimal switcher. Check what
`:restart` does on `nvim.exe` (named pipes, `stdpath('run')`) before
porting assumptions; `:connect ssh://` is not supported there by nvim
(Win32-OpenSSH has no `ControlMaster`), see
[SSH](#ssh-for-remote-hosts). *Exit:* the M4b exit test
on `nvim.exe`.

Status (2026-12-12): first pass in, not yet tried by hand.
- What `:restart` does on nvim.exe 0.13.0: the new server is started
  with the old argv (`--embed` included) and listens on its default pipe,
  `//./pipe/nvim.<pid>.0`; the `restart` event names that pipe and a
  `chan_config` of `{detach = false}`. Being `--embed`, it waits for a UI
  before reading its config, so the socket attach is what lets it start.
  It is not a child of the old nvim that Neoplex has to keep alive.
- Transports: `NvimAddress` parses nvim's pipe form (`//./pipe/name`,
  also `\\.\pipe\name`), `host:port` and Unix socket paths; `wslc://`
  (W5) and `ssh://` are recognised, and `ssh://` is refused with a reason
  until the Ssh host. Pipes are opened overlapped, so the reader thread's read
  and another thread's write don't wait for each other. A new pipe is
  retried for 10s after `:restart` and 2s after `:connect`.
- `NvimSession` (Neoplex.Core) ported from the Mac with the same rules:
  wait for the old channel to close on `restart`, `nvim_chan_set` the
  config, attach at the current size, mark the first batch fresh so the
  old frame stays up until the new server's first flush; `connect`
  attaches at once with `addr` set. Each client raises events on its own
  reader thread, so the session handles them under one lock, tagged by
  generation. `NvimClient` now tells a clean exit (the `neoplex.leaving`
  VimLeave notification, or a child's exit code), `:detach` (the pid is
  still alive) and a crash apart.
- The app: windows quit servers they started (directly or by
  `:restart`) and detach from others (with a 2s fallback if the server
  doesn't answer). `--server <addr>` attaches without spawning.
  Ctrl+Shift+O opens the switcher at the cursor: the current server's
  `serverlist({info = true})`, or a scan of `\\.\pipe\nvim*` probing
  each for its pid and `v:useractive`, plus SSH hosts from
  `%USERPROFILE%\.ssh\config` (shown, but disabled on nvim.exe). Picking
  one types `:connect`. A failed attach offers Go Back or Close Window.
  After a move the old font is kept until the new server's config has
  run, then its `guifont` is read directly, so `:restart` doesn't
  re-measure the grid twice.
- Tested (`NvimSessionTests`): three `:restart`s keep the size and end
  on a new pid with the old one gone; `:connect` to a `--listen` server,
  `:detach` leaving it running, `--server` and a killed server reported
  as lost; a failed connect offering the previous server; discovery.
  Smoke-tested in the app by sending `:restart` from outside.
- Still to do: the exit test by hand (ten restarts with splits and a
  float, watching for a flash; `:restart!`; `:restart +qall!`), the
  switcher and `:detach` from the keyboard, and closing a `--server`
  window with the close button. A `:connect` sent from a non-UI client
  (`--remote-send`) fails with E5768 when no UI has focus, as on the Mac.

> **Gate WA:** Neoplex is your Windows editor for a day, with nvim.exe.

### Phase WB: WSL containers

**W5. Container host (L).** A user-owned WSL container reached through
`wslc exec -i` ([WSL containers in detail](#wsl-containers-in-detail),
[wslc.md](wslc.md)): starting nvim in it, the Lua relay, `wslc://`
addresses, `restart`/`connect` routed back through the relay, a stopped
container started on demand with a "Starting <container>…" state,
discovery per container, first-run host choice, and the clipboard
through `exec`. Measure keystroke-to-flush latency through `wslc exec`
against `nvim.exe`; the budget is under 2 ms added at the median.
*Exit:* the M4b exit test against an nvim in the container; `:restart`
ten times there; `:detach`, close Neoplex, reopen from the switcher,
same session; `"+y` in the container pastes into Notepad; a terminal
`nvim --server <socket> --remote-ui` inside the container
(`wslc exec -it neoplex-dev …`) sees the same session.

Status (2026-12-12): first pass in. A WSL distro host was built first
and then removed the same day, because a distro stops about 15 s after
its last `wsl.exe` client and takes detached servers with it; see
[WSL containers in detail](#wsl-containers-in-detail).
- The relay: `Sources/NeoplexCore/Lua/relay.lua`, run by the
  container's own nvim (`--clean --headless --cmd "lua loadstring(…)"`,
  the script and socket path passed base64 on the command line, so
  nothing is installed and no quoting can break). It retries the connect
  inside the container, writes one `K` byte once connected (or a reason
  on stderr and exit 2), then copies bytes both ways. When the server
  closes the socket it exits 3 if the address still accepts connections
  (a `:detach`) and 0 if not, which is how Windows tells detach from
  crash without Linux pids.
- `wslc://<container>/<path>` connects (`WslcRelay`, `ProcessStream`).
  Unix addresses in `restart` and `connect` events from a container
  server are qualified back to `wslc://<container>/…`; TCP ones stay
  bare. The app's `--server wslc://…` goes through the same path.
- Starting nvim in a container: `Neoplex --container <name>` (and
  `NvimClient.Options.Container`) runs `wslc exec -i <name> nvim --embed`
  with the image's environment. Before the first start or relay per
  container, Neoplex runs `mkdir -p -m 700 "$XDG_RUNTIME_DIR"` in it; if
  that fails it runs `wslc container start` and tries once more.
  Container paths (command-line files, drops) are passed as they are;
  Windows paths are dropped with a message.
- TCP by default (WQ7): the server gets `--listen 0.0.0.0:<port>` on a
  free port the container publishes under the same number
  (`Wslc.PublishedPortsAsync`, `FreePortAsync`), and its address is
  `127.0.0.1:<port>`. `NvimAddress.Qualify` reads `0.0.0.0:<port>` as
  `127.0.0.1:<port>`. `NvimSession` carries the container across a
  `:restart` or `:connect` to a loopback port, and `--container` with
  `--server` names the container of a server reached by port.
  `Options.ContainerTcp = false` turns this off.
- An embedded server's `:detach`: `attach.lua` sends `neoplex.detached`
  from `UILeave` for its own channel (shared with the Mac, which ignores
  it), and a container child ends the connection itself 300 ms later
  unless VimLeave came first, in case `wslc.exe` keeps the Windows end of
  stdout open.
- Tested (`WslcTests`, against `neoplex-dev` on WSL 3.0.5, or
  `NEOPLEX_TEST_CONTAINER`): attach through the relay, `:restart` back
  through it, `:detach` then reattach, a killed server reported as lost,
  a missing socket's and a missing container's reasons, raw RPC through
  the relay, start in the container with a container file (a Windows
  file dropped), two `:restart`s of an embedded server (owned, so
  closing quits them), and `:detach` of an embedded server then reattach
  by its address. With `NEOPLEX_TEST_CONTAINER` set to a container
  that publishes ports (a scratch `neoplex-porttest` with 7700–7703),
  those same tests run over TCP, plus: two servers get two ports,
  `:restart` comes back on the same port, and nvim.exe `:connect`s to a
  container server by port, with `:detach` told from a crash. The relay
  path for an embedded server is forced in one test either way. The
  address, port-map and path rules are tested without a container.
- Next: discovery per container in the switcher, New Window in a
  container, first-run host choice, the latency measurement (`wslc exec`
  against nvim.exe), and finishing C7 on a real reboot.

> **Gate WB:** a week of daily work in the container without opening a
> terminal to run nvim.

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
`docs/design/notepad.md`: Mica behind the title bar and menu row, server
tabs in the title bar (one `NvimSession` and grid per tab, **+** as the
switcher popover, **X** to detach; WQ22), the
opaque editing surface with its rounded top corners, the menu bar row
with the gear, the Notepad-style status bar with fixed default segments
(the pluggable version comes in W12), light and dark chrome from nvim's
`background`, the transparency option (with the ClearType/grayscale
switch), and cursor animation. *Exit:* side by side with Notepad at the
same size, scale and theme, the title bar, menu row, status bar and
surface match in height, spacing and color; a Windows user would take
it for an inbox app.

Status (2026-12-12): server tabs in, not yet tried by hand.
- `EditorView` holds what `MainWindow` used to: one `NvimSession`, its
  grid, input box, mouse, blink and switcher. The window keeps every
  tab's view in one grid and shows the selected one; the others stay
  attached and get the window's size when shown again.
- Title bar: `ExtendsContentIntoTitleBar`, a tall caption, Mica, a
  `TabView` with a drag region after the tabs. The surface has rounded
  top corners, and it and the selected tab take nvim's background, so the
  tab joins the surface. Chrome turns light or dark with that background.
- Tabs reorder by dragging within the strip. `TabView`'s own transitions
  slide tabs on a move, add or close, and follow Windows' Animation
  effects setting (off means no animation, as Reduce Motion does on the
  Mac). A tab dropped outside the window stays put; tear-out is not designed.
- **+**: New nvim, New nvim in the container, then the discovered
  servers; one already open in a tab selects that tab. nvim.exe's
  `serverlist` lists only itself, so a local server's list adds the
  `\\.\pipe\nvim*` scan. **X** detaches, or asks Detach, Quit or Cancel
  for a server the tab started. The close button and Alt+F4 quit started
  servers and detach the rest; the window goes with its last tab. W8b
  changes this to detach from all (WQ23).
- Keyboard shortcuts for tabs and the Ctrl+Shift+O switcher are removed
  until they are designed; Ctrl+Shift+T, W and O go to nvim.
- Tabpage strip (2026-12-14, first pass): the app attaches with
  `ext_tabline`, so nvim draws no tabline row, and a `TabView` between the
  title bar and the surface shows the selected server's tabpages, while
  there is more than one (like `showtabline=1`). Click selects, the close
  button or a middle click runs `:tabclose`, + runs `:tabnew`, and a drag
  runs `:tabmove`. Each goes to nvim as a `<Cmd>` naming the tab by
  handle, and the strip redraws from the next `tabline_update`. The
  current tab takes nvim's background, so it joins the surface. Tested
  against nvim in `TablineTests`; not yet checked by eye in the app. Not
  yet: a modified dot, the tab context menu, the overview, a showtabline
  setting, and the Lua overrides (M11).
- Still to do: the menu bar row, the status bar, settings, transparency,
  cursor animation, and the side by side check against Notepad.

**W8b. Server identity, restore, new server and worktrees (L).** Design
in [design/server-identity-and-restore.md](design/server-identity-and-restore.md).
In order:

1. **Identity.** `Lua/identity.lua` runs inside each server and reads
   files only: cwd, repo root, git or jj, repo name, worktree or
   workspace, and git branch. The probe and an injected `DirChanged`
   notification deliver it. Tabs are labelled `repo · worktree` (or the
   folder outside a repo), the host first when it isn't local; the +
   menu groups servers by repo.
2. **Restore.** Each tab is saved as destination plus folder in
   `%LOCALAPPDATA%\Neoplex\state.json`, with a recent list in the +
   menu. At launch a tab reattaches by address, then by destination and
   root; otherwise it is a placeholder. Only the selected placeholder
   starts at launch, the rest when selected (WQ24). Quitting and closing
   a window detach from every server (WQ23).
3. **Tab context menu.** New worktree (git) or New workspace (jj), next
   to the main checkout by default (WQ25), run through the tab's own
   server with `vim.system`, then opened in a new tab; a list of the
   existing ones.
4. **New server wizard.** Destination (Local, a container, later SSH),
   folder, and for a repo: this checkout, an existing worktree, or a new
   one.

The quit, resume and worktree location settings come with W13a.
Status 2026-12-12: step 1 first pass done. `identity.lua` runs in the
probe and at attach, with a `DirChanged` autocmd that sends
`neoplex.identity`; tabs, tooltips, the window title and the grouped +
menu use it. Not yet checked by eye in the app.
Status 2026-12-13: step 4's first pass is the Create… dialog in the +
menu, with Recent (`recent.json`). Step 3 first pass done: the tab's
right-click menu with New worktree/workspace, the list of existing
ones, New server in this folder, Copy path, Open in Explorer, Detach
and Quit, running git and jj through the tab's own server
(`Lua/run.lua`). Tested through nvim in `NvimIntegrationTests`; not yet
checked by eye in the app.

*Exit:* two worktrees of one repo, one native and one in the container,
show as `neoplex` and `neoplex · <name>` grouped under `neoplex` in the
+ menu; quitting and relaunching brings both tabs back attached; after
`:qa` in one, relaunching shows it as a placeholder that starts when
selected; New worktree from the right-click menu opens a third tab on a
new branch.

### Phase WD: native UI

**W9–W12.** Multigrid, smooth scrolling, pane chrome, `ext_popupmenu`,
`ext_cmdline`, `ext_messages`, nvim's tabpages in a tab strip on top
of the editing surface (the left side holds the server sidebar, W8), the status bar in Notepad's style
with segments from `neoplex.nvim`, and pane chrome restyled with Fluent
tokens (Notepad has no splits, so Rex's pane ideas carry over in
Windows colors, corners and type). Each is a port of a finished Mac milestone with
the same exit test and the shared fixtures, so they go faster than the
Mac versions did. XAML does the chrome; the grid stays on the swap
chain. Sized L as a phase.

Status (2026-12-14): multigrid and smooth scrolling, first pass. The app
attaches with `ext_multigrid`. Each window's grid is drawn where `win_pos`
puts it, floats in `compindex` order at nvim's `screen_row`/`screen_col`
(or from their anchor), and the mouse goes to the grid under it, with a
drag kept on the grid it started in. The cursor, the IME box and the popup
menu are mapped to grid 1. A window that nvim says scrolled
(`win_viewport.scroll_delta`) is drawn from `ScrollAnimation`: the old
rows are kept, the new grid starts offset by the delta, and a critically
damped spring (about 0.3 s) brings it back to 0. A scroll that lands
mid-animation adds to the offset; a jump of more than a screen animates
one screen; the winbar and border margins stay put; and with Windows'
Animation effects off, the view jumps. Tested against nvim in
`MultigridTests`; not yet checked by eye. Not yet: text that follows the
fingers on a touchpad (the wheel still sends whole notches), float
blending, and pane chrome.

### Phase WE: Windows citizenship

**W13.** Split like M13:

- **W13a. Menus and settings:** the full-page settings view in
  Notepad's layout, with the same options as the Mac plus the container host;
  the menu bar row's full contents.
- **W13b. Documents and shell:** file associations, "Open with Neoplex"
  in Explorer's menu, a `neoplex`
  command through an app execution alias, single instance with
  redirected activation.
- **W13c. Multiple windows and the jump list:** the taskbar jump list
  is the Dock menu: running servers (native and per container), recents,
  New Window, New Window in a container.
- **W13d. Distribution:** MSIX with the bundled ConPTY files, signed (Azure Trusted Signing or an OV
  certificate), a winget manifest, updates through App Installer or
  Velopack (open question WQ9). Set up signing during Phase WA, as on the
  Mac.
- **W13e. Accessibility:** the grid exposed to Narrator through UI
  Automation's TextPattern.

**Exit:** Neoplex is your default Windows editor for a week.

### Phase WF: workspaces

**W14.** As [workspaces.md](workspaces.md), per host: stable socket
names inside each container and as named pipes natively, worktrees found
by asking the server (the [vcs-cwd concept](design/vcs-cwd.md) already
prefers asking nvim, which makes it host-neutral), recents in the jump
list, the sidebar grouped by host then repo. *Exit:* the M14 exit test,
with one worktree native and one in the container.

The **Ssh host** (Neoplex-run `ssh` with the shared relay, see
[SSH](#ssh-for-remote-hosts)) lands between W5 and W14,
once the container relay is solid: it is the same transport with another
launcher. *Exit:* the M4b exit test against a Linux host over SSH from a
window whose server is `nvim.exe`.

## Risks

| Risk | Why it matters | Mitigation |
|------|----------------|------------|
| IME on a custom-drawn surface in WinUI 3 | Without it, CJK users can't use the app | Spike first in W3; fall back to raw TSF over COM |
| Input latency in WinUI 3 | Editors are judged on it | Measure from W2 (key event → `nvim_input` → flush → present); keep the swap chain off the XAML layout path |
| Latency through the port forward or `wslc exec` | Every keystroke crosses it | Measure in W5 (first relay numbers in [wslc.md](wslc.md#test-results-2026-12-12): 0.7–2.3 ms round trips) |
| WSL containers turned off by policy | No Linux host for that user | Native stays the default host; enterprises can disable containers through Intune |
| Behavior drift between the two apps | Two codebases fix the same bug differently | Shared fixtures, key tables, Lua and specs; a fixture per bug |
| `:restart`/`:connect` differences on `nvim.exe` | Hard requirement 1 | Verify on Windows nightly at the start of W4b; file upstream bugs early |
| Fractional DPI rendering | Blurry or uneven cells | Snap metrics; pixel tests at four scales |
| Old system ConPTY garbles `:terminal` | `:terminal` is a daily tool in a GUI | Ship a newer ConPTY and put it on nvim's `PATH`; health check and fix button in settings |
| Maintenance load | Two native apps for one person | Port only once the Mac milestone is done; keep the Windows app a follower, not a co-lead |

## Open questions

| # | Question | Blocks | Recommendation |
|---|----------|--------|----------------|
| WQ1 | Minimum Windows version | W2 | Windows 11 22H2+. Windows 10 is out of support, and Mica and the title-bar APIs are Windows 11. |
| WQ2 | .NET version and AOT | W1 | **Decided 2026-12-11: .NET 11** (STS; move to the next LTS, .NET 12, when it ships). Try NativeAOT for startup time once W2 runs; keep it optional. |
| WQ3 | Own msgpack codec or MessagePack-CSharp? | W1 | Own codec on the library's low-level reader/writer, mirroring the Mac decision (#4) and keeping replay under our control. |
| WQ4 | Win2D or raw Direct2D for the reference renderer? | W2 | Vortice (raw D2D/DWrite), since W7 needs the same DirectWrite objects for the atlas; Win2D only if it saves real time in W2. |
| WQ5 | App shortcut policy without a Cmd key | W3 | All Ctrl and Alt chords to nvim; a short remappable Ctrl+Shift set for the app. |
| WQ6 | Default host on first run | W5 | Ask once; remember; per-window and per-workspace override. |
| WQ7 | TCP to container servers? | W5 | **Decided 2026-12-12: TCP is the default.** Servers Neoplex starts in a container listen on `0.0.0.0:<port>`, a port the container publishes on `127.0.0.1` under the same number, so their address is a plain `127.0.0.1:<port>` that every client can reach, nvim.exe's `:connect` included, and `:restart` keeps it. The relay and `wslc://` remain only for a container without published ports and for servers started on a Unix socket. A loopback port is open to other Windows accounts on the same machine; if shared machines matter later, a named-pipe broker (`\\.\pipe\nvim-wslc.*`, per-user by the pipe's permissions) keeps the open-protocol property without a port. |
| WQ8 | Bundle `nvim.exe`? | W2, W13d | No, as on the Mac (#3): find it. Offer `winget install Neovim.Neovim` when it is missing. Never install nvim into a container: it comes from the user's image. |
| WQ9 | Packaging and updates | W13d | MSIX (needed for the modern Explorer menu and the execution alias) + winget; Velopack only if MSIX updates prove painful. |
| WQ10 | WSL distros as a host? | W5 | **Decided 2026-12-12: no.** A distro stops about 15 s after its last `wsl.exe` client, taking detached servers with it, and supporting it needs a login-shell probe, path translation and keep-alive workarounds. WSL containers replace it (WQ21). |
| WQ11 | One repo or two? | W0 | One repo (layout above). |
| WQ12 | Does the Windows app track the Mac app's versions? | W13d | Same protocol version for `neoplex.nvim` and the chrome protocol; independent app versions. |
| WQ13 | Show Notepad's menu bar row by default? | W8 | Yes, as Notepad does, with a View option to hide it. The server switcher and gear move into the title bar when it is hidden. |
| WQ14 | How does native nvim get a newer ConPTY? | W2 | Bundle `Microsoft.Windows.Console.ConPTY`'s files in the MSIX and prepend their directory to nvim's `PATH`; install next to `nvim.exe` only on request. **Checked 2026-12-12:** the `PATH` route works with an unpackaged build. `conpty.dll` looks for `OpenConsole.exe` in an architecture folder beside it (`x64\`, `arm64\`), as the package lays it out. Still to check from inside an MSIX install (W13d). |
| WQ15 | SSH: own Ssh host, and should Neoplex take over `:connect ssh://` on `nvim.exe`? | after W5 | Yes to an Ssh host run by Neoplex with the shared relay (containers stay on the `wslc exec` relay). Don't intercept `:connect ssh://` at first; the switcher and `--server ssh://…` use the Ssh host. Revisit if nvim adds Win32-OpenSSH support. |
| WQ21 | A WSL container (`wslc`) as the Linux host? | W5 | **Decided 2026-12-12: yes, and the only Linux host** (it replaces the WSL distro host, WQ10). Design in [wslc.md](wslc.md): one user-owned container reached through `wslc exec -i`. **Tested 2026-12-12 (C1–C7):** a running container keeps the session up, `wslc exec -i` is binary-safe, and the relay works. Run `wslc.exe`, not the API: the API can't join the CLI's session, and an API session dies with the app. Projects go in a volume, since Windows bind mounts are as slow as `/mnt/c`. A stopped session or container comes back on the next `wslc` call or `wslc container start`. Left: whether anything starts the session after a real reboot. |
| WQ22 | What do the title-bar tabs show? | W8 | **Decided 2026-12-12: connected servers. Changed 2026-12-14: they are rows in a collapsible left sidebar, grouped by repo as in the [sidebar concept](design/sidebar.md), not title-bar tabs; the title bar keeps a sidebar button, + and the window title.** Each tab holds its own `NvimSession` and grid, so one window can hold several servers (the Mac's one session per window, #6, doesn't carry over). Background tabs stay attached at the window's size, so switching is instant. **+** opens the server switcher as a popover (connect or create); **X** detaches, or asks Detach or Quit for a server the window started. nvim's tabpages go in a tab strip on top of the editing surface (decided 2026-12-14). |
| WQ23 | Quitting the app or closing a window: detach from servers Neoplex started, or quit them? | W8b | **Decided 2026-12-12: detach from all.** Servers keep running, so the next launch reattaches at once. **X** → Quit on a tab, or `:qa`, ends a server. Changes W8's current close behavior. A quit setting (detach, quit started servers, ask) comes later ([design](design/server-identity-and-restore.md#customization-later)). |
| WQ24 | Restored tabs whose server is gone: start them all at launch, or when selected? | W8b | **Decided 2026-12-12: only the selected tab at launch**; the others start when first selected, so launch doesn't boot every container. A resume setting (restore, restore without starting, start fresh; start selected, all or none) comes later. |
| WQ25 | Where do new worktrees and jj workspaces go? | W8b | **Decided 2026-12-12: next to the main checkout**, `<parent>/<repo>.<name>`, editable in the dialog. A location pattern setting, per destination, comes later. Removing follows Mac #17: an explicit item, server stopped, tree clean, confirm, never delete a branch. |

## Not planned: web views

**Decided 2026-12-12: not planned.** Every web idea is dropped: the
Markdown view, the browser view in an nvim window, `gx` into it, and
web pages as title-bar tabs next to server tabs. The blocker is
sign-ins. WebView2 keeps its own user data folder, there is no
supported way to use Edge's live profile, and Edge's cookies and
passwords are encrypted so only Edge can read them. A browser where
you sign in to every site again is worse than switching to Edge.
Edge's bookmarks could have been read (the `Bookmarks` file in the
profile folder is JSON), but bookmarks without sign-ins don't fix
that. The Markdown view goes too, since it was to share the same
WebView2 host. `gx` keeps nvim's default and opens the system browser.

The design is kept below for reference, in case this changes.

### Design

Two features that Notepad and Intelligent Terminal point at and that a
grid cannot do well: a **formatted Markdown view** you edit in place,
like Notepad's Markdown formatting, and an **embedded browser** for
docs, previews and local dev servers. Both are WebView2 (the Evergreen
runtime is part of Windows 11, and WinUI 3 has a `WebView2` control
that composes with the rest of the XAML), so they share one hosting
layer, one security model and one rule:

**A web view is a different renderer for an nvim window, never a
second editor.** Each one sits over the area of an nvim window whose
buffer stands for it, so splits, tabs, `:close`, `:only`, `<C-w>`
motions, sessions and `:restart` keep working, and the tabpage bar
still shows nvim's tabpages (hard requirement 2). Neoplex learns where each
window is from `win_pos` and `win_float_pos` (`ext_multigrid`, W9),
draws the web view in that rectangle, and draws nothing from the
window's own grid underneath. Floats, the popup menu and the cmdline
stay above it, because under multigrid they are their own surfaces
(`ext_popupmenu` and `ext_cmdline` are XAML already).

#### Markdown tabs

Notepad now stores light formatting as Markdown and switches between
the formatted view and the Markdown source. Neoplex takes the
formatted view, not the toolbar: headings at size, bold and italic
drawn as such, list bullets, links, code blocks, tables and images,
with the Markdown markers hidden except on the cursor's line (the "live
preview" style that Obsidian made common). On the cursor's line the
source shows as written, so the cursor column is a real column of the
buffer.

- **Source of truth.** The nvim buffer. Neoplex calls
  `nvim_buf_attach` for the buffer and re-renders from
  `nvim_buf_lines_event`s; there is no second copy of the document to
  merge. The file on disk stays plain Markdown, byte for byte.
- **Keys go to nvim** by default (open question WQ16). Insert mode,
  `dw`, `.`, macros, `:s`, undo and plugins all work on the formatted
  text, because they work on the buffer; the view only redraws. The
  cursor, the mode and the visual selection come from `neoplex.nvim`
  (`CursorMoved`, `ModeChanged`, `getregionpos()`), sent with
  `rpcnotify` and throttled like status bar segments. A mouse click maps
  the rendered position back to a buffer position and calls
  `nvim_win_set_cursor`.
- **Notepad-style editing** is the alternative for people who don't
  want modal editing in this view: the editor in the web view takes the
  keys, and each change goes to nvim as `nvim_buf_set_text` with the
  `changedtick` it was based on (a mismatch re-syncs from the buffer).
  Undo stays nvim's, one undo step per burst of typing.
- **Turning it on.** A per-tab toggle in the View menu and the status
  bar ("Formatted" / "Markdown"), a remappable Ctrl+Shift chord, and
  `:Neoplex markdown on|off|toggle`. With the option on, a buffer with
  `filetype=markdown` opens formatted. `w:neoplex_view = 'markdown'` is
  the state, so `:restart` and sessions bring it back.
- **Engine.** CodeMirror 6 with its Markdown language and live-preview
  decorations, bundled in the app and served from a virtual host
  (`SetVirtualHostNameToFolderMapping`), never from the network. It
  edits text, not a rich document tree, which is what makes the round
  trip lossless; a WYSIWYG editor that re-serializes Markdown would
  rewrite `*` as `_` and renumber lists.
- **Images and links on other hosts.** A relative image in a buffer on
  `nvim.exe` loads from disk; in a container or over SSH Neoplex asks nvim for the bytes (`vim.fn.readblob`) and
  answers WebView2's `WebResourceRequested`. A link to another `.md`
  file is `:edit` in nvim; a web link follows `gx` (below).
- **Colors and fonts** come from the colorscheme's highlight groups
  (`@markup.heading`, `@markup.link`, `Normal`, …) and from `guifont`
  for code, so the formatted view matches the grid next to it.

#### Browser view

A browser in a window: docs next to the code, a dev server's page
beside the component that renders it, the PR you are reviewing. Like
Intelligent Terminal's docked pane, it sits beside the grid without
disturbing it.

- **In nvim it is a buffer.** `neoplex://browser/1`, `buftype=nofile`,
  not modifiable, in an ordinary window. Opening a page opens that
  buffer in a split (vertical by default, `:vertical`/`:tab` modifiers
  respected); `:q` closes the browser; `<C-w>` moves through it.
  When focus is in the browser, keys go to the page; a short set of
  app chords (and `<C-w>` with `g:neoplex_browser_ctrl_w = true`) returns
  focus to nvim.
- **Commands** (from `neoplex.nvim`): `:Browse [url]` (no url: the
  current page or the start page), `:BrowseBack`, `:BrowseForward`,
  `:BrowseReload`, and `:Browse!` to send the current page to the
  system browser.
- **Profile.** One WebView2 user data folder per Windows user
  (`%LOCALAPPDATA%\Neoplex\WebView2`), so sign-ins persist; an
  InPrivate option for a window (open question WQ19).
- **Local servers.** `localhost` in a page is Windows' localhost. A
  server in a container is reached only on a port the user published
  (`wslc run -p 127.0.0.1:<port>:<port>`). A `localhost` URL from an SSH server
  means the remote machine, so Neoplex's Ssh host should offer to
  forward the port (`ssh -L`) and rewrite the URL (open question WQ20).
- **Security.** Pages get no host objects (`AddHostObjectToScript` is
  not used) and no bridge to nvim. Only Neoplex's own pages (the
  Markdown view, on its virtual host) may `postMessage` to the app, and
  the app checks the origin of every message. Downloads go to the
  user's Downloads folder with WebView2's own UI.

#### `gx` in the browser view

Since nvim 0.10, `gx` finds the URL or path under the cursor and calls
`vim.ui.open()`, which starts the system handler (the default browser,
through the Windows shell on `nvim.exe`, through `xdg-open` or nothing
in a container). `vim.ui.open`
is a plain Lua function meant to be replaced, so `neoplex.nvim`
replaces it, but only while a Neoplex UI is attached to this server and
only for web URLs:

```lua
local system_open = vim.ui.open

vim.ui.open = function(path, opt)
  local chan = require('neoplex').ui_channel()  -- nil in a terminal-only session
  if chan and path:match('^https?://') and vim.g.neoplex_gx ~= 'system' then
    vim.rpcnotify(chan, 'neoplex_browse', {
      url = path,
      win = vim.api.nvim_get_current_win(),  -- where to split from
    })
    return nil, nil  -- no process to wait for, no error
  end
  return system_open(path, opt)
end
```

- `ui_channel()` finds Neoplex's channel among `nvim_list_uis()` by the
  client info Neoplex sets (as in [OSC status](design/osc-status.md)),
  so a terminal `--remote-ui` on the same server keeps the system
  handler, and a server Neoplex has detached from goes back to it.
- Defaults: `gx` opens web URLs in the browser view, and a `gX` mapping
  (`neoplex.nvim` adds it only if `gX` is free) opens them in the
  system browser; `vim.g.neoplex_gx = 'system'` swaps the two. Files
  and other schemes keep going to the system handler.
- `file://` and paths to `.html` files open in the browser view too,
  read through `WebResourceRequested` for a container or SSH host,
  whose files Windows can't open.
- Check `gx`'s code in the supported nvim (0.13) before relying on
  `nil, nil`: in 0.10 it only reads the error, and in later versions it
  may wait on the returned process.

#### Sending page information back to nvim

Yes, both ways that matter: the page's state is pushed into nvim as it
changes, and its content is pulled on request. nvim never runs anything
a page sends; page text is data.

**Pushed, always (cheap):** on WebView2's `SourceChanged`,
`DocumentTitleChanged`, `NavigationCompleted` and `HistoryChanged`,
Neoplex sets buffer variables on the browser buffer and fires an
autocmd, through the API (`nvim_buf_set_var`, `nvim_exec_autocmds`),
never by building an Ex command from page text:

| Variable | Value |
|----------|-------|
| `b:neoplex_url` | the current URL |
| `b:neoplex_title` | the document title |
| `b:neoplex_loading` | `true` while a navigation is in progress |
| `b:neoplex_can_go_back`, `b:neoplex_can_go_forward` | history state |
| `b:neoplex_status` | the HTTP status of the last navigation, or the error |

and `User NeoplexBrowse` with `data = { buf, url, title, event }`. A
statusline, a tabline or a plugin reads these like any buffer variable.
The buffer name stays `neoplex://browser/N`, so mappings can rely on it;
the title lives only in the variable. The
sidebar (W14) can list open pages per workspace from the same
variables.

**Pulled, on request:** `require('neoplex').browser.get(what, cb)` with
`what` one of `text` (`innerText`), `markdown` (the readable article,
converted with Readability and Turndown, bundled), `selection`,
`links` (href and text), or `html`. nvim sends `rpcnotify(chan,
'neoplex_browser_get', { id, buf, what })`; Neoplex runs a bundled
script with `ExecuteScriptAsync` and answers with `nvim_exec_lua`,
calling the callback by `id`. It is asynchronous, so a slow page never
blocks nvim; a cap (default 2 MB) truncates with a note. Built on it:

- `:BrowseRead`: the page as Markdown in a new scratch buffer
  (`filetype=markdown`), for quoting, searching, or handing to an LLM
  plugin.
- `:BrowseYank [reg]`: the selection, or the URL with no selection,
  into a register.
- `:BrowseLinks`: the page's links in the location list; `<CR>` opens
  one in the browser view.
- A **Send to Neovim** item in the page's context menu
  (`ContextMenuRequested`), which puts the selection in the unnamed
  register and fires `User NeoplexBrowseSend`, for a mapping to paste
  where you want it.

**Also possible, not planned:** keeping a text snapshot of the page in
the browser buffer's lines, so `/`, `y` and plugins see the page with
no API. It is easy to add on `NavigationCompleted`, but large pages and
pages that change without navigating make it a stale, expensive copy;
`:BrowseRead` covers the need on demand.

The protocol (`neoplex_browse`, `neoplex_browser_get`, the variables
and the autocmds) goes in `chrome-protocol.md` next to the status bar,
platform-neutral, so the Mac app can implement it with `WKWebView` and
the same `neoplex.nvim`.

### Roadmap items (were phase WG)

Needs multigrid (W9) for window positions and the chrome protocol
(W12) for `neoplex.nvim`.

**W15. Browser view and `gx` (M).** The WebView2 host over an nvim
window, the `neoplex://browser/N` buffer, focus moving between page and
nvim, `:Browse` and friends, the `vim.ui.open` override, the pushed
`b:neoplex_*` variables and `User NeoplexBrowse`, the pulled `get`
requests with `:BrowseRead`, `:BrowseYank` and `:BrowseLinks`, and the
context menu item. *Exit:* `gx` on a URL in a container buffer opens it in a
split; `:BrowseRead` on that page gives Markdown in a buffer; a
statusline showing `b:neoplex_title` updates as you click around; a
terminal `--remote-ui` on the same server still opens the system
browser; `:restart` brings the split back with its page.

**W16. Markdown tabs (L).** CodeMirror 6 in the shared host, the
buffer-attached render, keys to nvim with cursor, mode and selection
from `neoplex.nvim`, mouse mapping, highlight groups as theme, images on
all three hosts, and the Notepad-style editing option. *Exit:* a day of
writing docs in the formatted view; `git diff` after editing shows only
the intended changes (no re-serialized Markdown); undo, `.` and a macro
work there as in the grid.

### Risks

| Risk | Why it matters | Mitigation |
|------|----------------|------------|
| Web views over the grid | Floats or the cursor hidden under a page; focus fights between WebView2 and the grid; memory per WebView2 | Only after multigrid, so floats are separate surfaces; one shared WebView2 environment; views created lazily and suspended (`TrySuspendAsync`) when hidden |
| Page content reaching nvim | A page could try to inject commands | No host objects, origin-checked messages from Neoplex's own pages only, page data set through the API as values, never built into Ex commands |

### Open questions

| # | Question | Blocks | Recommendation |
|---|----------|--------|----------------|
| WQ16 | Markdown view: keys to nvim, or Notepad-style editing? | W16 | Keys to nvim by default (vim works on formatted text); Notepad-style editing as a per-view option for people who don't want modal editing there. |
| WQ17 | Browser as an nvim window, or a pane outside nvim's layout? | W15 | An nvim window with a `neoplex://browser/N` buffer: tabs stay tabpages, and layout, `:q` and sessions come for free. A docked pane outside the layout only if splits prove awkward. |
| WQ18 | What does `gx` open by default? | W15 | The browser view for http(s) and local `.html`; `gX` (if free) for the system browser; `g:neoplex_gx = 'system'` swaps them. |
| WQ19 | WebView2 profile and privacy | W15 | One persistent profile per Windows user; an InPrivate window option; no sync with Edge's profile. |
| WQ20 | `localhost` URLs from an SSH server | W15, after the Ssh host | Offer to forward the port through Neoplex's Ssh host and rewrite the URL; never forward without asking. |
