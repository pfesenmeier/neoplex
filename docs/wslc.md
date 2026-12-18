# A WSL container as Neoplex's Linux host

Status: **closed exploration (2026-12-18).** WSL containers were
Neoplex's Linux host from 2026-12-12 to 2026-12-18 and are now dropped:
`Wslc`, `WslcRelay`, `wslc://` and `--container` are gone. WSL distros are
the Linux host again, next to Windows with no mode, and Neoplex keeps a
distro running while it knows of a server in it; see
[design/hosts.md](design/hosts.md). This file is kept for the tests and
measurements (C1–C7), which still describe how WSL behaves, and for
`relay.lua`, which started here and is still used.

What it said when it was current:

## Why

A WSL distro is a poor home for servers that outlive the UI. WSL stops
a distro about 15 s after its last `wsl.exe`-started process ends, and
a detached nvim does not count (checked 2026-12-12 on WSL 2.7.3 with
systemd: the orphaned nvim moves under systemd, whose services never
count against WSL's idle shutdown). Fixing that from the app (hidden
keep-alive `wsl.exe`, changing `.wslconfig`) would be a WSL workaround,
and Neoplex is not the place for those.

WSL containers (`wslc`, generally available since 2026-09-29) are made
to be long-lived and managed: a named container, volumes, an image
built from a file, and a CLI and API for starting processes in it. The
design: **one dev container that the user owns and Neoplex connects
into.**

## The shape

**The user owns the container.** They create it once, by hand or with a
setup command Neoplex documents:

```powershell
wslc build -t neoplex-dev .
```

```powershell
wslc volume create neoplex-home
```

```powershell
wslc volume create neoplex-src
```

```powershell
wslc run -d --name neoplex-dev --restart always -p 127.0.0.1:7700-7709:7700-7709 -v neoplex-home:/home/dev -v neoplex-src:/src neoplex-dev sleep infinity
```

- `-p 127.0.0.1:7700-7709:7700-7709` publishes ten ports on Windows'
  loopback under the same numbers, one per nvim server Neoplex starts
  there (TCP by default, below). Ports can only be published when the
  container is created, so an existing container without them has to be
  recreated (its volumes are kept). `--network host` isn't supported.

- The image comes from a `Containerfile`: a base distro, nvim, git, the
  user's toolchains, `USER dev`, and `ENV` for PATH and the rest. The
  tests showed it also needs:
  - `tini` as the entrypoint (`ENTRYPOINT ["/usr/bin/tini", "--"]`), to
    reap exited servers and to stop quickly. `sleep infinity` as PID 1
    does neither, and `wslc run` has no `--init`.
  - `/src` created and owned by `dev`, or the volume mounts as
    `root:root`.
  - `ENV XDG_RUNTIME_DIR=/tmp/run-dev`, with that directory created
    `700` and owned by `dev`, so `serverlist()` finds sockets.
- `/home/dev` (dotfiles, nvim state, plugins) and `/src` (projects) are
  named volumes. They are ext4 inside the session's `storage.vhdx`, so
  they are fast and survive a rebuilt image. Projects must live there:
  a Windows folder bind-mounted in is about 300 times slower (C6).
- The container's main process is `sleep infinity`. nvim servers are
  started with `exec`, so a server can quit or `:restart` without taking
  the container down. A detached server is started with
  `sh -c 'nohup nvim --listen … >/dev/null 2>&1 &'`, because
  `wslc exec -d` waits for the process to exit.
- `--restart always` brings the container back whenever the session
  starts again (C7). Without it the container stays stopped until
  `wslc container start`.

**Neoplex is only a client.** The Container host, next to Native (and
later Ssh), starts servers over `wslc exec -i`'s stdio and reaches them
over TCP:

| Job | Container host |
|---|---|
| Start a server | `wslc exec -i neoplex-dev nvim --embed --listen 0.0.0.0:<port> --cmd "call serverstart()"`, on a free published port (`Wslc.NvimStartInfo`, `Wslc.FreePortAsync`) |
| Reach a running server | `127.0.0.1:<port>`, plain TCP through the published port; a server on a Unix socket only through `wslc exec -i neoplex-dev nvim --clean --headless` + `relay.lua` (`WslcRelay`) |
| Discovery | probe the published ports, or `discover.lua` over `exec` (not built yet) |
| Environment | none to ask for: the image sets it |
| Clipboard | the app's `g:clipboard` provider over RPC |
| Addresses | `127.0.0.1:<port>`; `wslc://<container>/<socket>` (`NvimAddress.Wslc`) for the relay |
| Stopped target | any `wslc` call boots the session (about 3.5 s); `wslc container start neoplex-dev` (360 ms) if the container is still stopped (`Wslc.EnsureRunningAsync`) |

**TCP by default (decided and tested 2026-12-12).** nvim has to listen
on `0.0.0.0`: the forward arrives on the container's own interface, and
a server on `127.0.0.1` inside gets nothing. With nothing listening, the
forward still accepts on Windows and then drops the connection, so
Neoplex asks nvim for an answer rather than trusting a connect. A TCP
address works for every client, nvim.exe's own `:connect` included, and
`:restart` keeps it. A container with no published ports falls back to
the Unix socket and the relay, and Neoplex says so.

`NvimSession` sees a `Stream` either way. The app takes
`--container <name>` to start nvim in a container,
`--server 127.0.0.1:<port>` (with `--container <name>` to say which
container it is in) or `--server wslc://<container>/<socket>` to attach
to one running there.

### The CLI, not the API

Decided by C4: the host runs `wslc.exe` through `ProcessStream`. The
reasoning, kept for the record:

`Microsoft.WSL.Containers` (NuGet) has what an in-process host needs:

- `Session.OpenContainer(nameOrId, outputMode)` opens an existing
  container.
- `Container.CreateProcess(ProcessSettings)` then `Process.Start()` runs
  a process in it.
- `Process.GetInputStream()` (needs `EnableStandardInput`) and
  `Process.GetOutputStream(StandardOutput)` (needs
  `ProcessOutputMode.Stream`) are WinRT streams. `Exited` and
  `ExitCode` replace the relay's exit-code read.

But a `Session` is created from `SessionSettings(name, storagePath)`, so
the app names its own session. The docs don't say whether it can join
the CLI's `wslc-cli-<user>` session. If it can't, the app would own a
container the user can't `wslc exec` into, which breaks "the user owns
the container". So start by running `wslc.exe` through `ProcessStream`.
Move to the API only if it can open the CLI's container and is
measurably faster.

C4 answered this: the API can't join the CLI's session
(`WSLC_E_SESSION_RESERVED`), and a session the app creates ends, with
its containers, when the app releases it.

## What it fixes and what it doesn't

Fixes:

- **Servers meant to outlive the UI have a home** that is designed to
  stay up, instead of a distro that stops when its last terminal closes.
- **No login-shell probing.** The environment is in the image, so there is
  no shell to run and parse for nvim's path and `PATH`.
- **Reproducible.** The `Containerfile` is the dev environment; a new
  machine is a `wslc build` away.
- **Isolated from the user's distros**: a separate VM, and `.wslconfig`
  doesn't apply.

Doesn't fix:

- **Reboot and log-off still stop it.** Ending the session kills every
  container and every server in it. The containers and their data stay,
  and `--restart always` containers come back once a `wslc` call starts
  the session again. Whether anything starts the session by itself
  after a real reboot is still to check (C7). A detached server lives
  as long as the container, and that is the honest limit.
- **Files aren't visible to Windows** when they live in a named volume:
  there is no `\\wsl.localhost` equivalent. Explorer "Open with
  Neoplex", drag and drop, and path translation only work for folders
  bind-mounted from Windows, which are far slower: warm `git status` on
  a 22k-file repo takes 32 s there against 0.1 s on a volume (C6).
- **No Compose.** It doesn't matter for one container.

## Unknowns, to settle by test

| # | Question | Why it matters | How to test |
|---|---|---|---|
| C1 | Does a running container keep the session VM up past `session.idleTimeout` (default 30 s)? The docs don't define "idle". | If not, this has the same problem as the distro. Raising `idleTimeout` in `%LOCALAPPDATA%\wslc\settings.yaml` is then the user's documented setting, not an app workaround. | **Yes, passed.** See results. |
| C2 | Is `wslc exec -i` stdio binary-safe, and what are its flags? | msgpack RPC needs a clean byte pipe. | **Yes, passed.** `-i -t -u -w -e --env-file -d` are now in `wslc exec -?`. See results. |
| C3 | Latency and throughput of `wslc exec -i` | The switcher and typing feel | The latency measurement planned for W5, `wslc exec` against nvim.exe. First numbers are in the results. |
| C4 | Can an API `Session` open a container the CLI created, and does an API container show in `wslc container list`? | Decides whether the API is ever usable without breaking user ownership | **No**: the CLI's session is reserved, and an API session dies with the app. See results. |
| C5 | Does a Unix socket in the container work for the relay (`$XDG_RUNTIME_DIR` set, `serverlist()`)? | Discovery and `:restart` routing | **Yes, passed**, once the directory exists. See results. |
| C6 | Bind-mount speed for a Windows folder | Whether Windows-side projects are usable | **Too slow**: as slow as `/mnt/c` in a distro. See results. |
| C7 | What happens on reboot: does the container remain, stopped, with its volumes? | First-run and "Starting…" state | **Partly answered** by ending the session; a real reboot is still to do. See results. |

## Test results (2026-12-12)

Setup: WSL 3.0.5.0 (kernel 6.18.58.1) from `wsl --update`, which needed
a UAC prompt. `wslc.exe` is in `C:\Program Files\WSL`, and a shell
started before the update doesn't have it on PATH. The image was
`debian:trixie-slim` with the nvim 0.13.0 release tarball, `USER dev`
(uid 1000) and `ENV XDG_RUNTIME_DIR=/tmp/run-dev`; building it took
27 s. It ran with the two volumes and `sleep infinity`, as in
[The shape](#the-shape).

**C1, lifetime: passed.** All in session `wslc-cli-<user>`, served by
`wslcsession.exe`:

- The container ran with no clients. It was still `Up` at 35 s, 65 s
  and 5 min, with 235 s between the last two checks and no `wslc`
  calls in that gap.
- A `nohup` nvim server in it with nothing attached was still running
  after 5.5 min with no client calls. The session stayed up, and so
  did the container (`Up 18 minutes`, never restarted).
- The session's creator process exited long before; the session
  doesn't depend on it.
- So the default `idleTimeout` doesn't stop a session whose container
  is running. Raising it isn't needed.

**C2, stdio: passed.** A probe test (not committed) used the real
`NvimSession` with `Options.Executable` set to a `.cmd` shim running
`wslc exec -i neoplex-dev nvim %*`:

- Binary-safe both ways. 1 MiB holding every byte value went in as a
  msgpack bin argument, and its sha256 in the container matched.
  1 MiB with every control character (NUL, CR, LF, ^Z) plus multibyte
  text came back identical.
- `relay.lua` over `wslc exec -i neoplex-dev nvim --clean --headless …`
  reached a server in the container: `v:servername` was right, and the
  same 1 MiB echo matched.
- The image's `USER` and `ENV` apply to `exec` with no flags (`id`
  gives `dev`).
- Killing the `wslc exec -i` client ends an embedded nvim, because it
  reads EOF, so nothing is orphaned.

**C3, first numbers** (one run each, nvim warm, the container already
running):

| | Embed over `wslc exec -i` | Relay over `wslc exec -i` |
|---|---|---|
| Attach or connect | 238 ms (whole `StartAsync`) | 155–160 ms to the relay's `K` |
| 1 MiB echo | 13–26 ms | 19–25 ms |
| `nvim_get_mode` round trip | 0.7–0.9 ms | 1.2–2.3 ms |

A bare `wslc exec neoplex-dev true` takes 170–210 ms. `wsl.exe --exec
true` takes 240 ms when the distro is warm and 6.6 s when it is
stopped.

**C5, sockets: passed.** `serverlist()` gives
`/tmp/run-dev/nvim.<pid>.0`, but only once `$XDG_RUNTIME_DIR` exists.
Nothing creates it in a container, so the image or the host has to
(`mkdir -p -m 700`).

**Surprises that change the plan:**

- **`wslc exec -d` doesn't detach the client.** `wslc.exe` stays until
  the process exits (`exec -d … sleep 3` returned after 3 s). This
  happens whatever its stdio is: redirected, `/dev/null` or a console.
  Detach with the shell instead:
  `wslc exec <c> sh -c 'nohup nvim --listen … >/dev/null 2>&1 &'`
  returns in about 1 s. A process outlives a killed `wslc.exe` client
  either way.
- **`sleep infinity` as PID 1 doesn't reap zombies.** Killed detached
  servers stay `<defunct>`. `wslc run` has no `--init`, so the image
  needs a reaper as its entrypoint (`tini`, or
  `ENTRYPOINT ["/usr/bin/tini", "--"]`).
- **A volume mounted at a path the image doesn't create is owned by
  root** (`/src` was `root:root 755`). The `Containerfile` should
  create `/src` owned by `dev`.
- `wslc run` has `--restart` (a policy), `--init` is missing, and
  `wslc system session list/enter/run/shell/terminate` exist.

**C6, bind mounts: too slow for real projects.** A shallow clone of
`microsoft/vscode` (22,612 files, 528 MB) on `C:`, bind-mounted with
`-v C:\c6:/win` (it shows as `virtiofs`), against a copy in a named
volume (ext4) in the same container. `git grep` stands in for ripgrep,
which the image lacks. Times in ms. The first `git status` is cold; the
other columns are the warm runs:

| | `git status` cold | `git status` warm | `git grep -c TODO` | `find -type f` |
|---|---|---|---|---|
| Container, named volume | 3,592 | 101–104 | 705–805 | 102 |
| Container, Windows bind mount | 109,366 | 32,464–32,531 | 39,489–39,583 | 7,078 |
| Distro, `/mnt/c` (9p) | 289,330 | 32,408–32,534 | 22,540–24,026 | 14,447 |
| Windows git on `C:` | 6,938 | 332–372 | 1,940–2,001 | |

- The bind mount is about 300 times slower than a volume for a warm
  `git status`, and 50 times slower for a grep. Against `/mnt/c` it is
  the same for status, faster for walking the tree and slower for
  reading files.
- Copying the repo from the bind mount into the volume (`cp -a`) took
  2.5 min.
- So projects belong in the `/src` volume. Windows-side folders work
  only for small trees, and features that need Windows paths (Explorer
  "Open with Neoplex", drag and drop) aren't worth building for this
  host.

**C7, reboot: stand-in passed, real reboot still to do.** Ending the
session (`wslc system session terminate`, which takes the session's VM
down as a reboot would) with `neoplex-dev` (restart policy `no`) and a
second container `neoplex-c7` (`--restart always`) running:

- `terminate` took 11 s. `sleep infinity` as PID 1 ignores SIGTERM, so
  both were killed after the stop timeout and show `Exited (137)`.
  `tini` as the entrypoint should make this quick and clean.
- Both containers remain, stopped. The volume (a file in `/home/dev`)
  and the container's own layer (a file in `/tmp`, and
  `$XDG_RUNTIME_DIR`) were kept. The `<defunct>` zombies were gone.
- Nothing starts the session again by itself. The next `wslc` call
  does (`container list` took 3.5 s, with a new session ID and creator
  PID), and only then did `neoplex-c7` start. `neoplex-dev` stayed
  `Exited` until `wslc container start`, which took 360 ms.
- So the Container host must handle a stopped container: show
  "Starting…", run `wslc container start`, then connect. The first call
  after a reboot pays for the session's boot (about 3.5 s here).

Left for a real reboot: whether the session (and so `neoplex-c7`) is up
after log-on before any `wslc` call. `neoplex-c7` is left in place for
that. Check `tasklist /FI "IMAGENAME eq wslcsession.exe"` before running
any `wslc` command, then `wslc container list -a`.

**C4, API sessions: the API can't use the CLI's container, so stay on
the CLI.** A console app with `Microsoft.WSL.Containers` 3.0.5 (it
needs a `net*-windows10.0.26100.0` target; 19041 fails to load the
Windows SDK projection):

- `new Session(new SessionSettings("wslc-cli-<user>", <the CLI's
  storage path>)).Start()` fails with `WSLC_E_SESSION_RESERVED`
  (0x80040607). The CLI's session, and so its containers, are out of
  reach of the API.
- An app-named session (`neoplex-c4`, its own storage folder) works:
  `LoadImage` of a `wslc image save` tar (2.6–6.4 s), `CreateContainer`,
  `Start`, and `CreateProcess` (`id -un` gave `dev`, 308 ms).
- Its container doesn't show in `wslc container list`, but the CLI can
  reach it with the global `--session` option:
  `wslc --session neoplex-c4 container list -a` lists it and
  `wslc --session neoplex-c4 exec neoplex-c4-ctr …` runs in it. The
  session shows in `wslc system session list`.
- **An API session lives only as long as the app's `Session` object.**
  Disposing it, without `Terminate`, ended the session at once
  (`--session neoplex-c4` then gives `WSLC_E_SESSION_NOT_FOUND`) and
  killed the container. The container and its storage remain on disk,
  and the next run reopened it as `Exited`.
- Reading process output: the .NET `AsStreamForRead` wrapper fails
  with "Only InputStreamOptions::None is supported", so a host would
  read `IInputStream.ReadAsync(…, InputStreamOptions.None)` itself.

That last point settles it: servers in an app-owned session would die
with the app, which is the problem this exploration is meant to solve.
The Container host runs `wslc.exe`, against the user's CLI session.

## Requirements

- WSL 2.9.3 or later (the GA release ships in the normal `wsl --update`).
  The dev machine is on 3.0.5 since 2026-12-12.
- Windows version and admin needs aren't stated in the docs.
- Enterprises can turn WSL containers off or limit registries through
  Intune, so the Native host stays the default and the Container host is an
  option.

## Alternatives considered

- **SSH into the container** (`sshd` inside, `-p 127.0.0.1:2222`, which
  `wslc` binds to loopback by default). It would share code with the
  planned Ssh host, but adds keys and `sshd`, and has the same C1
  lifetime question. Running processes through `exec` is simpler.
- **Docker or Podman containers** via `docker exec -i` / `podman exec -i`.
  Same pattern, and a Container host that takes the command as a
  setting covers them too. They bring their own VM and install.
- **Hyper-V sockets straight to the container VM.** Same per-boot VM ID
  and admin problems as for a WSL distro: the VM's ID only comes from admin-only calls (`hcsdiag list`) and changes every boot.

## Next step

The first pass of the Container host is built on `wslc.exe` and its
tests pass against `neoplex-dev`. Left:

- Fix the setup as [The shape](#the-shape) now describes: `tini`, `/src`
  and `$XDG_RUNTIME_DIR` in the `Containerfile`, `--restart always`,
  `-p 127.0.0.1:7700-7709:7700-7709` (so recreate `neoplex-dev`, which
  has no published ports), and `nohup` rather than `exec -d`. Neoplex creates `$XDG_RUNTIME_DIR`
  itself before the first start, so an image without it still works.
- Finish C7 on a real reboot: `neoplex-c7` is left in place for it.
  Remove it afterwards with `wslc container stop neoplex-c7` and
  `wslc container rm neoplex-c7`.
- Discovery per container in the switcher, New Window in a container,
  first-run host choice, and the latency measurement (W5 in
  [windows.md](windows.md#phase-wb-wsl)).

## Sources

- [WSL container overview](https://learn.microsoft.com/en-us/windows/wsl/wsl-container)
- [Get started with WSL containers](https://learn.microsoft.com/en-us/windows/wsl/tutorials/wsl-containers)
- [WSL container settings](https://learn.microsoft.com/en-us/windows/wsl/wsl-container-settings)
- [GA announcement](https://blogs.windows.com/windowsdeveloper/2026/09/29/wsl-containers-now-generally-available/)
- [WSL containers API reference](https://wsl.dev/api-reference/) and [C# known gaps](https://wsl.dev/api-reference/csharp/known-gaps/)
- [The New WSL Container, decoded](https://pisinger.github.io/posts/wsl-container-decoded/) (third party, written against the preview)
