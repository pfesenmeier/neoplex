# Hosts: Windows and WSL side by side

Status: built, 2026-12-18. This is the reference for where nvim runs on
Windows and how servers on different hosts reach each other. It replaces
the "WSL mode" design and the WSL container design ([wslc.md](../wslc.md),
now a closed exploration).

## What it does

- **No mode.** Windows and every installed distro are always available.
  Windows and WSL servers can be open at once, and the server menu lists
  them side by side, grouped by where they live (Windows, `WSL · <distro>`,
  Remote).
- **Two hosts, one interface.** Everything specific to a host sits behind
  `INvimHost` (`Neoplex.Core/Hosts/`). The rest of Core and the App ask the
  host, never "is this WSL?".
- **No WSL containers.** `Wslc`, `WslcRelay`, `wslc://`, the published-port
  logic and `--container` are gone. A distro is the only Linux host.
- **Settings say what to run.** Which nvim (`nvim.exe` on Windows or
  `nvim` in WSL), which distro, which folder. That is the default for a new
  server, and the + dialog can change it per server. Changes apply to the
  next new server; nothing restarts.
- **Cross-host `:connect` works both ways** without SSH or TCP, through
  bridges that exist only while they're needed.

## The host layer

```csharp
public interface INvimHost
{
    HostId Id { get; }            // HostId.Windows, or HostId.Wsl("Ubuntu")
    string Label { get; }         // "Windows", "Ubuntu"
    bool Available { get; }

    // Starting
    Task<ProcessStartInfo> EmbedStartInfoAsync(string? nvim, IReadOnlyList<string> arguments, string? folder, IReadOnlyList<string> pathPrefix);
    Task<string?> FindNvimAsync();

    // Reaching
    bool Owns(NvimAddress address);
    Task<Stream> ConnectAsync(NvimAddress address, TimeSpan retry, CancellationToken cancel);
    Task<List<KnownServer>> DiscoverAsync(CancellationToken cancel);

    // Paths
    string? FromWindowsPath(string path);   // C:\x → /mnt/c/x; null when the host can't see it
    string? ToWindowsPath(string path);     // /home/me → \\wsl.localhost\Ubuntu\home\me
    Task<string?> HomeAsync();
    Task<List<string>?> DirectoriesAsync(string folder, CancellationToken cancel);
}
```

| Class | Start | Connect | Discover | Paths |
|-------|-------|---------|----------|-------|
| `WindowsHost` | `nvim.exe --embed` (found by `NvimLocator`) | named pipe, TCP | `\\.\pipe\nvim*` scan plus identity probe | as they are |
| `WslHost(distro)` | `wsl.exe -d <d> --exec env <login env> nvim --embed` | `relay.lua` run by the distro's nvim over `wsl.exe` | one headless nvim that finds the distro's sockets and asks each for its identity | `/mnt/<drive>` and `\\wsl.localhost\<distro>` |

`HostId` is `Windows` or `Wsl(distro)` (distro names compare without case)
and is written as `windows` or `wsl:<distro>` in JSON. `Hosts` is the
registry: `Hosts.Windows`, `Hosts.Wsl(distro)`, `Hosts.Get(id)`,
`Hosts.For(address)`, and `Hosts.DistrosAsync()` (installed distros,
without `docker-desktop` and `rancher-desktop`). `WslExe` holds the
`wsl.exe` details: the distro list, the login shell's environment and
nvim path, and the server scan.

`WslHost` finds nvim and the environment the way a terminal would: it runs
the user's login shell once and keeps what the login changed (PATH and the
like, but not per-session variables such as `WSL_INTEROP`).

TCP addresses still work for servers the user started with
`--listen host:port`, but Neoplex never starts one on TCP.

### Addresses say which host they're on

| Address | Host |
|---------|------|
| `//./pipe/nvim.4242.0`, `\\.\pipe\x` | Windows |
| `127.0.0.1:7700` | Windows (TCP the user set up) |
| `wsl://Ubuntu/run/user/1000/nvim.123.0` | the distro `Ubuntu` |
| `ssh://host` | not yet |

`NvimAddress.Qualify(reported, host)` turns what a server reports into one
of these: a socket path from a WSL server becomes `wsl://<distro>/…`,
`0.0.0.0` becomes `127.0.0.1`, and a bridge endpoint (below) becomes the
server behind it, so Neoplex always connects directly. `NvimTransport`
hands each address to `Hosts.For(address).ConnectAsync`.

### Servers and settings

`NvimClient.Options` takes one `ServerSpec`:

```csharp
public sealed record ServerSpec(HostId Host, string Folder, string? Nvim = null);
//   Folder: in the host's own path style ("" = the host's home)
//   Nvim:   a binary to use instead of the one the host finds
```

File arguments are translated with `FromWindowsPath`, and
`NvimClient.Host` says where the server runs. `RecentServers` keeps one
`recent.json` with the host in each entry. On load, entries without a
host are Windows, container entries are dropped, and the old
`recent-wsl-*.json` files are merged in and deleted.

`AppSettings` holds the default spec:

```json
{ "defaultServer": { "host": "wsl:Ubuntu", "folder": "~/src", "nvim": null } }
```

The old `host`/`distro` fields are read once: "WSL mode" in a distro
becomes a default server in that distro. The settings page has three rows:
**Neovim** (`nvim.exe (Windows)` or `nvim in WSL`, plus an optional path,
whose placeholder shows what was found), **Distribution** (shown only for
WSL) and **Folder** (with the + dialog's folder completion). Each choice
saves at once.

On the command line, `--host windows|wsl:<distro>` picks the host for the
new server. `--nvim` applies only on Windows, and `--folder` and files are
translated for the host. With no arguments the default spec starts.

### The server menu

The server menu (`Ctrl+Shift+O`, or the menu button) groups rows by host: a
`Windows` group, one `WSL · <distro>` group per distro, and `Remote` (SSH
and non-loopback TCP). Each host's group lists its open views, a "New
nvim" row (marked `default` on the default host) and its recent folders.
Running servers that discovery finds show `running · pid N` in their
group. SSH hosts from `~/.ssh/config` are listed under Remote, greyed out,
until SSH lands.

## Bridges

When *Neoplex* connects (menu, sidebar, restore) it reaches any host
through `INvimHost.ConnectAsync`. Bridges are for the other clients:
nvim's own `:connect`, `serverlist()` and completion inside a server, and
`nvim --server` from a shell. Both directions have the same shape: a
listener on one side that, for each connection, runs `relay.lua` to the
other side. Neoplex owns both listeners. `HostBridges` keeps them matched
to what's attached and what discovery knows, refreshing every 15 s while
anything is attached.

### When a bridge exists

- **Windows → WSL pipes**, while a Windows server is attached: one pipe per
  known WSL server.
- **WSL → Windows sockets** in a distro, while a server in that distro is
  attached: one socket per known Windows server.

When the last attached server on a host goes, its bridges go after a
30 s grace period, so a `:restart` or a quick switch doesn't rebuild them.
When a server `:connect`s to an address before the bridge has it, the
session asks `HostBridges.ReachableFrom` for one on the spot.

### Keeping distros alive

WSL stops a distro about 15 s after its last `wsl.exe` process ends,
which kills detached servers there. While Neoplex knows of a server in a
distro, attached or detached, `WslHost.KeepAlive` holds one `wsl.exe`
running `cat` on an open stdin. It ends when Neoplex quits, so a detached
WSL server doesn't outlive Neoplex.

### Windows → WSL (nvim.exe reaches a socket in a distro)

`nvim.exe` can't `:connect` to `wsl://`. For each WSL server, Neoplex
serves a named pipe in-process (`WslPipeBridge`, current user only):

```
\\.\pipe\neoplex.wsl.Ubuntu+run+user+1000+nvim.123.0
  └─ per connection: relay.lua over wsl.exe to /run/user/1000/nvim.123.0
```

The name is the distro and the socket path with `/` written as `+`, so it
maps back without a table. Paths with `+` or `\` in them get no pipe. The
`neoplex.` prefix keeps these pipes out of the Windows scan (which takes
only `nvim*`), and `Qualify` maps them back to `wsl://…`.

### WSL → Windows (nvim in a distro reaches a named pipe)

A Linux nvim can only `:connect` to a Unix socket or TCP. One process per
distro (`WslSocketBridge`, running `bridge.lua` in the distro's own
`nvim --clean --headless`) serves a socket per Windows server:

```
$XDG_RUNTIME_DIR/neoplex/win/nvim.4242.0      (folder 0700, socket 0600)
  └─ per connection: nvim.exe, started through WSL interop, running relay.lua to //./pipe/nvim.4242.0
```

Neoplex adds and removes sockets with `add`/`remove` lines on the
bridge's stdin; the bridge answers `ok` or `err` lines, and removes
everything and exits when stdin closes. nvim's own
`serverlist({peer = true})` searches `stdpath('run')`'s parent, so the
bridge sockets show up in `:connect` completion in the distro with no
extra hook. When a WSL server `:connect`s to one, `Qualify` maps the
socket back to `//./pipe/nvim.4242.0`, and Neoplex connects straight to
the pipe.

### What the bridges don't cover

- **Distro to distro.** Sockets aren't shared between distros (except
  under `/mnt/wsl`). Neoplex itself connects fine; nvim's own `:connect`
  across distros doesn't.
- **SSH.** Unchanged; see windows.md, SSH.
- **Interop turned off** in `/etc/wsl.conf`: no WSL → Windows bridge.

## Decisions

### The relay on Windows is nvim.exe

The plan had two options for the WSL → Windows relay: socat plus
npiperelay, or a small `neoplex-pipe-relay.exe` of our own. The spike
(2026-12-18, Ubuntu 24.04, nvim 0.13) found a third that needs neither:

- socat isn't in a stock Ubuntu, so option A would have needed an install
  in every distro.
- `nvim.exe --clean --headless` running `relay.lua`, started from inside
  the distro through interop, connects to a Windows pipe and relays RPC
  correctly, with the same "K" handshake and exit codes as the other
  direction.

So the bridge runs the user's own `nvim.exe` as the relay. Nothing is
installed on either side, there's no exe of ours that WSL interop has to
reach inside a package folder, and errors follow `relay.lua`'s protocol in
both directions. The cost is an nvim.exe start (about 100 ms) per
connection, which only `:connect` pays.

### Bridges only for distros with an attached server

Bridging every running distro would let a plain WSL shell reach Windows
servers, but it would keep every distro Neoplex has seen alive and needs
polling for distros that start. Bridges follow attached servers instead:
the main use, `:connect` inside servers Neoplex shows, is fully covered,
with no standing cost. A per-distro "always bridge" setting can come
later if it's wanted.

## Tests

`HostsTests` covers address parsing, `Qualify` round trips, bridge names
and how a new server's spec is chosen. `ServerSpecTests` covers
`recent.json` and settings migration. `WslParsingTests` covers `wsl.exe`
output and path translation. `WslTests` runs against a real distro
(`NEOPLEX_TEST_DISTRO`, or the default one; skipped without WSL or nvim):
start, discover and relay to a WSL server; nvim.exe `:connect` to it
through a bridge pipe; and the distro's nvim `:connect` to a Windows
server through a bridge socket.

## Open questions

1. **Grace period:** 30 s is a guess; watch it in use.
2. **Distro → distro `:connect`** through `/mnt/wsl`: worth it later, or
   never?
3. **Packaged (MSIX) builds:** the bridges run only nvim.exe and the
   distro's nvim, so the package folder shouldn't matter; check when
   packaging lands.
