# Neoplex for Windows

A native Windows client for Neovim, in C# and WinUI 3. The plan, with its
milestones (W0–W16) and open questions, is in [docs/windows.md](../docs/windows.md).

## Status

The first slice of W1 and W2:

- **Neoplex.Core** (`net11.0`, no Windows APIs): msgpack codec, msgpack-rpc,
  typed redraw events, the UI model with copy-on-write snapshots, the
  recording format, key translation for Windows, finding `nvim.exe`, an
  `nvim --embed` client, and the Lua both apps send, embedded from
  `Sources/NeoplexCore/Lua`. Ported from `Sources/NeoplexCore`.
- **Conformance:** the shared key table `fixtures/keys.json`, and the
  recordings in `fixtures/replay` ([formats](../docs/recording-format.md)), which replay to
  the same screen nvim reported and to a **byte-identical** `.snapshot`
  (`ReplayFixtureTests`).
- **Neoplex.App** (WinUI 3, unpackaged): one window on one embedded nvim.
  Draws grid 1 with Win2D on each flush (colors, bold, italic, reverse,
  all underline styles, strikethrough, cursor shapes with blink and the
  busy state), snapped to device pixels at fractional scales and
  re-measured when the window moves to another monitor; keys go to nvim
  (Ctrl and Alt chords, Alt as Meta, AltGr as text, dead keys and the
  emoji panel through `CharacterReceived`); mouse clicks, drags and the
  wheel; resizing (throttled to one request per 50ms); focus; the title
  from nvim; files dropped on the window open with `:drop`. Fonts from `guifont`
  (family, `hN`, `b`, `i`, later entries as fallbacks for characters the
  first lacks; unknown names are reported in `:messages`) and `linespace`.
  The newer ConPTY from `Microsoft.Windows.Console.ConPTY` is copied to
  `conpty\` next to the exe and put first on nvim's `PATH`, so
  `:terminal` uses it (`ConPtyTests` checks this).
- **neoplex-replay**: prints the snapshot a recording ends with, or with
  `--sent`, what the UI sent to nvim.

`:restart`, `:connect` and `:detach` (W4b): a window follows nvim to the
new server over its named pipe or TCP address, and `--server <addr>`
attaches to a running server.

WSL (W5): Windows and every installed distro are available at once, with
no mode (see docs/design/hosts.md). `--host wsl:<distro>` starts the new
server in that distro (`--host windows` on Windows); with no `--host` the
default server from Settings starts. A WSL server's address is
`wsl://<distro>/<socket>`, reached through `relay.lua` run by the
distro's nvim. `--folder` and file arguments are Windows paths,
translated for the distro (`C:\src` becomes `/mnt/c/src`), or Linux paths
as they are. The server menu (Ctrl+Shift+O) groups servers by Windows,
each distro and Remote. Bridges let nvim's own `:connect` reach the other
side: nvim.exe through a `\\.\pipe\neoplex.wsl.*` pipe, the distro's nvim
through a socket in `$XDG_RUNTIME_DIR/neoplex/win/`. `WslTests` runs
against `NEOPLEX_TEST_DISTRO` or the default distro and skips without
WSL or nvim there.

Not yet: font lookup by full name (`guifont=JetBrains_Mono_Bold`), the Direct3D renderer, the Notepad-style chrome. See
the roadmap in docs/windows.md.

The renderer is Win2D for now, which docs/windows.md (WQ4) allows for W2;
Vortice Direct2D/Direct3D replaces it in W7.

## Build and run

Needs Windows 11 22H2+, the .NET 11 SDK and Neovim 0.13+. No Visual Studio
needed: the Windows App SDK comes from NuGet and is copied next to the exe.

```powershell
cd windows
dotnet build src/Neoplex.App
.\src\Neoplex.App\bin\x64\Debug\net11.0-windows10.0.22621.0\win-x64\Neoplex.exe [--nvim path] [--record session.nvrec] [--allow-old-nvim] [files...]
dotnet test tests/Neoplex.Core.Tests
dotnet run tools/neoplex-replay.cs -- [--sent] session.nvrec
```

nvim is found from
`--nvim`, `NEOPLEX_NVIM`, `PATH` (a Scoop shim resolves to the real exe),
then the winget, Scoop and Chocolatey locations. The log is
`%LOCALAPPDATA%\Neoplex\neoplex.log`.

The fixtures are compared byte for byte, so `.gitattributes` keeps Git
from converting their line endings on Windows.

## Layout

```
Neoplex.slnx
src/Neoplex.Core/        platform-neutral core (MsgPack, Rpc, Redraw, Model, Replay, Input, Nvim)
src/Neoplex.App/         WinUI 3 app: MainWindow (session, input), GridRenderer (Win2D), Win32 (key state, layout)
tests/Neoplex.Core.Tests xUnit: msgpack, model, keys, the shared replay fixtures, a live nvim
tools/neoplex-replay.cs  recording inspector (a single-file app)
```
