# Proposal: server identity, restore, new-server wizard and worktrees (Windows)

Status: **proposal; quit, resume and worktree location decided
2026-12-12** (see [Decisions](#decisions), WQ23–WQ25 in
[windows.md](../windows.md)). Planned as W8b. Builds on
[vcs-cwd.md](vcs-cwd.md) (written for the Mac),
[workspaces.md](../workspaces.md) and the title-bar server tabs of W8
([windows.md](../windows.md), WQ22).

Four parts, each built on the one before, then the settings that come
later:

1. **Identity:** the repo name, the git worktree or jj workspace, and,
   outside a repo, the working directory of each nvim server, shown on its
   tab and in the menus.
2. **Restore:** remember which servers were attached or added, and bring
   them back after quitting.
3. **New server wizard:** pick a destination and a folder, then start a
   server.
4. **Tab context menu:** right-click a tab in a git or jj repo to start a
   server on a new worktree.

> **Verify before building.** jj and git flags here are from memory.
> Check them, especially those marked *verify*.

---

## 1. Identity

### nvim works out its own identity

On the Mac, [vcs-cwd.md](vcs-cwd.md) has Neoplex read `.git` and use
`proc_pidinfo`. On Windows that doesn't work well:

- Servers in WSL have Linux paths Windows reads only through `\\wsl.localhost`.
- SSH servers come later.
- Windows has no cheap way to read another process's working directory.

So idea 10 of that doc ("run it on the server") becomes the main path.
One script, `Lua/identity.lua`, runs inside each server and returns a
small table. It works the same for local, container and SSH servers. It
only reads files, so it takes microseconds and never starts a process.

### What the script returns

```lua
{
  cwd      = getcwd(-1, -1),      -- the server's global cwd, not one window's :lcd
  home     = vim.uv.os_homedir(), -- so Neoplex can show ~
  root     = vim.fs.root(cwd, { '.jj', '.git' }),  -- nearest repo root, realpath'd
  vcs      = 'jj' | 'git' | nil,  -- jj wins when the repo has both .jj and .git
  repo     = 'neoplex',           -- repo name (rules below)
  worktree = 'w8-tabs' | nil,     -- nil for the main checkout or default workspace
  ref      = 'main' | 'a1b2c3d' | nil,  -- git only, from HEAD; jj in phase 2
}
```

How each case is detected, with no subprocess:

| Case | Detected by | Repo name | Worktree |
|---|---|---|---|
| git, main checkout | `.git` is a directory | root folder's name | nil |
| git worktree | `.git` is a file `gitdir: X`, and `X/commondir` exists | common dir is `<main>/.git`, so the parent folder's name; for a bare repo `foo.git`, the name minus `.git` | root folder's name |
| git submodule | `.git` file, no `commondir` | root folder's name | nil |
| jj, default workspace | `.jj/repo` is a directory | root folder's name | nil |
| jj, other workspace | `.jj/repo` is a file pointing at `<main>/.jj/repo` | `<main>`'s name | root folder's name (*verify* against the real workspace name) |
| not a repo | no marker | nil | nil; the label uses the cwd's folder name, or `~` |

On the C# side: `ServerIdentity(Cwd, Root, Vcs, Repo, Worktree, Ref)`,
parsed like `KnownServer` and attached to it.

### How Neoplex gets it

1. **Servers in the + menu.** `ServerDiscovery.ProbeAsync` currently calls
   `nvim_eval "[getpid(), v:useractive]"`. It calls `nvim_exec_lua` with
   `identity.lua` instead, under the same timeout. Servers found through
   the attached server's `serverlist` get probed too, because `serverlist`
   has no cwd. A server that doesn't answer keeps its last known identity,
   or falls back to today's address name.
2. **Attached tabs.** On attach, Neoplex installs a small autocmd, injected
   the same way as the clipboard and relay code:
   ```lua
   autocmd DirChanged global,tabpage → rpcnotify(chan, 'neoplex_identity', identity())
   ```
   It sends one notification at attach and another on each directory
   change. This is used instead of the `chdir` UI event, which follows the
   current window's `:lcd` and would make the tab label flicker as you move
   between windows.
3. **Ref updates (phase 2).** Inside nvim, `vim.uv.new_fs_event` watches the
   worktree's `HEAD` for git, or `.jj/repo/op_heads/heads` for jj, and
   re-sends the notification after a short debounce. nvim does the
   watching, so this works the same in containers.
4. **jj ref and workspace name (phase 2).** These run asynchronously
   through `vim.system`, so nvim never blocks:
   ```
   jj log -r @ --no-graph --ignore-working-copy -T 'change_id.shortest() ++ " " ++ bookmarks'
   ```
   `--ignore-working-copy` keeps the poll from taking jj's lock. For the
   exact workspace name, try `jj workspace list` with a template (*verify*
   that it accepts `-T`) and fall back to the folder name.

### How it's displayed

**Tab label.** Today it is `Host · <pipe name>`, and the pipe name says
nothing useful.

| Situation | Label |
|---|---|
| Main checkout | `neoplex` |
| Other git worktree or jj workspace | `neoplex · w8-tabs` |
| Not in a repo | `scratch`, or `~` |
| Not a local server | the host goes first, small and dimmed: `ubuntu ▸ neoplex · w8-tabs` |
| Two tabs would have the same label | add the ref, then the pid |
| Still starting | `Local · starting…`, as now |

The ref stays out of the label: it's long, it changes often, and the tab
strip has to stay narrow.

**Tooltip:** repo, worktree and ref; then the root, and the cwd if it
differs; then the host and the address.

**Window title:** nvim's `titlestring` if the user has set `'title'`,
otherwise `<label> — Neoplex`.

**+ menu:** grouped by repo instead of one flat list.

```
neoplex
  ✓ main                      Local
    w8-tabs · w8-tabs-branch  Local
    scratch-ws · qzxyv        ubuntu
dotfiles
    main                      Local
Other
    ~                         Local  (pid 4120)
─────────
ssh hosts…
```

Each repo name is a disabled header item. The host or pid sits in the
right-hand column through `KeyboardAcceleratorTextOverride`, a known
WinUI trick that is still a hack. If it looks wrong, use a custom item
template. Servers outside any repo go under "Other", labelled by cwd.

### Edge cases

- **Paths.** Realpath them inside nvim. Compare without regard to case or
  slash direction for local Windows servers, and exactly for Linux ones.
- **Detached HEAD.** Show the short sha.
- **A repo with both .jj and .git.** Treat it as jj and ignore git's HEAD,
  which jj always leaves detached.
- **`:tcd` per tabpage.** One server can span several repos. For v1 the
  server tab uses the global cwd. Per-tabpage roots can come later, in the
  vertical tabpage bar.
- **Repo name source.** The folder name by default. An optional setting
  could use the remote URL's name, for clones that are named oddly.

---

## Groundwork: describe a server by where it runs and its folder

Restore, the wizard and worktrees all describe a server the same way:

```csharp
record Destination  // Local | Container(name) | Ssh(host), the last one later
record ServerSpec(Destination Where, string Folder)  // Folder in the destination's own path style
```

Two gaps in the current code:

- `AppArguments` has no folder.
- `NvimClient.Options.WorkingDirectory` was always a Windows path, mapped
  into the container by `Wslc.ToContainerPath`. A folder that exists only
  inside the container, like `/home/me/src/x`, couldn't be expressed.
  (Since 2026-12-18 the folder is in `ServerSpec`, in the host's own path
  style; see [hosts.md](hosts.md).)

So `AppArguments` gets a `Folder`, and the working directory becomes a
path in the destination's own style.

---

## 2. Restore tabs across quit and relaunch

### What gets saved

`%LOCALAPPDATA%\Neoplex\state.json`, written whenever tabs change and
again on quit:

- **Windows:** the frame, the tab order and the selected tab.
- **Each tab:** its `ServerSpec`, its last address, its last identity
  (repo, worktree, label), whether Neoplex started it, and when it was
  last used.
- **A separate recent list** of about 20 `ServerSpec`s, most recent first.
  Tabs you closed stay in it.

### Restoring

Pipe names like `nvim.<pid>.0` and container ports change from run to
run, so a tab is matched by destination and folder, not by address. For
each saved tab, in order:

1. Probe the saved address. If it answers and its root still matches,
   reattach.
2. Otherwise, run discovery and look for a server with the same
   destination and root, then attach to it. This is why identity comes
   first.
3. Otherwise, show a placeholder tab with the saved label, for example
   `neoplex · w8-tabs` and a "stopped" note, with **Start** and **Remove**
   buttons.
   - The selected tab starts on its own.
   - Background tabs start when first selected, so launch doesn't boot
     five containers at once.

Restored tabs whose server can't be found don't all start at launch
(decided 2026-12-12, WQ24). Only the selected tab starts; every other
placeholder starts the first time it is selected. **Start** on a
placeholder starts it at once.

### Quitting detaches

Quitting the app, or closing a window with its close button or Alt+F4,
**detaches** from every server, including the ones Neoplex started
(decided 2026-12-12, WQ23). The servers keep running, so the next launch
is an instant reattach, and step 3 only matters after a reboot or a
`:qa`. To end a server, use **X** → Quit on its tab, or `:qa` inside it.

This changes W8's current behavior, where the close button and Alt+F4
quit the servers the window started. Closing one tab with **X** still
asks Detach, Quit or Cancel for a server the tab started.

Unsaved buffers no longer hold up quitting, because detaching loses
nothing.

Saving buffers and layouts (`:mksession`) stays out of scope.

**Later, optional:** stable pipe names (`\\.\pipe\neoplex.<folder>.<hash>`),
as in [workspaces.md](../workspaces.md), so step 1 nearly always hits even
after a restart. Not needed at first, because step 2 already covers it.

---

## 3. New server wizard

> **First pass built (2026-12-12) as one dialog, not three steps**
> (`ServerPopover` in a `ContentDialog`), opened by **Create…** in the + menu.
> Since 2026-12-18 ([hosts.md](hosts.md)) the menu is grouped by host
> (Windows, each WSL distro, Remote), each with New nvim and its recent
> folders. The form has Where (Windows or each WSL distro), Folder
> (completion on the chosen host; Browse… on Windows; `~` is the home
> folder) and Start. Containers were dropped. Recent servers live in
> `%LOCALAPPDATA%\Neoplex\recent.json` until `state.json` exists. The
> folder is checked before starting. Not yet: repo detection and the
> worktree step, and the nvim.exe version next to Windows.

The + menu becomes:

```
New nvim                  (one click, as now)
New nvim in ubuntu
New server…               (the wizard)
───────
Recent ▸                  (ServerSpecs not running: one click starts them)
───────
Connect
  neoplex
    ✓ main …              (grouped by repo, see part 1)
```

The wizard is a `ContentDialog` with three short steps. It opens with the
last choices filled in.

1. **Destination.** Local, showing the nvim.exe version; each wslc
   container, running or stopped; SSH hosts, greyed out until SSH support
   exists. Listing containers needs a new `Wslc.ListContainersAsync`.
2. **Folder.**
   - A path box with completion, plus recent folders for that destination.
   - **Local:** Browse… opens the Windows folder picker.
   - **Container:** the picker only works for bind mounts (the folders
     `ToContainerPath` can map). Otherwise completion lists directories by
     running a command in the container through `wslc exec` (over SSH
     later).
   - **Detecting a repo:** run the same `identity.lua` headless at the
     destination (`nvim -l identity.lua <dir>`, printing JSON), so the
     detection isn't written a second time in C#.
3. **Repo (only when the folder is a git or jj repo).** Choose one:
   - Use this checkout
   - Open an existing worktree or workspace, from a list
   - Create a new one, with the same form as part 4

The dialog ends with a summary line, such as "Start nvim in **ubuntu** at
**/home/me/src/neoplex**", and a **Start** button. The new spec goes into
Recent.

---

## 4. Right-click a tab

> **First pass built (2026-12-13).** The menu has New worktree… or New
> workspace…, Worktrees ▸ or Workspaces ▸ (each with its branch; checked
> when a tab or a discovered server is in it; picking one selects that
> tab, connects, or starts a server there), New server in this folder,
> Copy path, Open in Explorer (local only), Detach, and Quit server for
> one the tab started. Commands run through the tab's server by
> `Lua/run.lua` (`vim.system`, result sent back as `neoplex.run`), so nvim
> never blocks. `identity.lua` now also returns `main`, the main
> checkout, which the default folder is next to. The dialog knows git's
> local branches: an existing one is checked out, a new one is made from
> From (default `HEAD`). Not yet: Remove worktree.

| Item | Shown when |
|---|---|
| New worktree… (git) or New workspace… (jj) | the tab's identity has a repo |
| Worktrees ▸ or Workspaces ▸, listing all of them; running ones are checked, picking one switches to or starts it | the tab's identity has a repo |
| New server in this folder | always |
| Copy path / Open in Explorer | always; Explorer only for local folders |
| Detach / Quit server | always; Quit only for servers this tab started |
| Remove worktree… (later) | the tab is a worktree, not the main checkout |

### The New worktree dialog

- **Name:** git asks for a branch, new or existing. jj asks for a
  workspace name and a revision, defaulting to `@`.
- **Base:** git defaults to the current HEAD.
- **Location:** next to the main checkout, `<parent>/<repo>.<name>`, for
  example `…/neoplex.w8-tabs` (decided 2026-12-12, WQ25). The path can be
  edited in the dialog; a setting for the pattern comes later (see
  [Customization](#customization-later)).
- **Preview:** the exact command it will run.

### Running it

The command runs through the tab's own server, as `nvim_exec_lua` calling
`vim.system`. That server is already at the right destination with the
right paths and PATH, so containers and SSH need no special handling.

- **git:** `git worktree add [-b <branch>] <path> [<base>]`
- **jj:** `jj workspace add --name <name> -r <rev> <path>`
- **Repo with both .jj and .git:** always the jj command.

On success it starts a new server at that destination and path, in a new
tab next to this one. On failure the dialog stays open and shows git's or
jj's error output.

### Remove worktree (later)

Quits that tab's server first, refuses if the tree has uncommitted
changes, asks to confirm, and never deletes a branch. For jj it runs
`jj workspace forget` and then deletes the folder, because forgetting a
workspace doesn't delete its files.

---

## Order of work

1. **Identity:** `identity.lua` (files only), the probe, the attach and
   `DirChanged` notifications, the tab label, tooltip and title, and the
   grouped + menu. Tests:
   - Pure C# tests for label formatting and duplicate labels.
   - An integration test in `NvimIntegrationTests` that builds a temporary
     git repo with a worktree, and a jj repo with a second workspace when
     `jj` is on PATH, and checks what the script returns for each.
2. **Restore:** `ServerSpec`, the folder on `AppArguments`, `state.json`,
   restore with placeholders started on selection, Recent in the + menu,
   and quit and window close changed to detach.
3. **Tab context menu:** New worktree/workspace and the list of existing
   ones. A small dialog that reuses the command path through the server.
4. **Wizard:** New server…, reusing the part 4 form.
5. **Later:** ref updates by file watching, jj bookmark or change id and
   exact workspace name, stable pipe names, Remove worktree, SSH
   destinations, dirty state and ahead/behind (as in
   [vcs-cwd.md](vcs-cwd.md)), and the quit, resume and worktree location
   settings (with W13a's settings page).

## Customization (later)

The decisions above are the defaults. Each becomes a setting on the
settings page (W13a), stored with the other settings, not in
`state.json`. None of this is in the first build.

### Quit

**When the app quits or a window closes:**

| Option | What happens |
|---|---|
| **Detach from all servers** (default) | Every server keeps running. |
| Quit servers Neoplex started | W8's current behavior: started servers quit, others detach. Asks first when a server has unsaved buffers. |
| Ask | One dialog listing the servers Neoplex started, each with Detach or Quit, plus "Remember my choice". |

**Per tab, later:** a "Quit this server when the app quits" toggle in the
tab's context menu, for throwaway servers. It overrides the setting above
for that tab and is saved with the tab in `state.json`.

### Resume

**When the app starts:**

| Option | What happens |
|---|---|
| **Restore tabs** (default) | As in [Restoring](#restoring). |
| Restore tabs, but don't start stopped servers | Running servers are reattached; stopped ones stay placeholders until **Start**. Useful when containers are slow to boot. |
| Start fresh | One new tab with a new local nvim, as today. Saved tabs stay in Recent. |

**Starting stopped servers:**

| Option | What happens |
|---|---|
| **Selected tab only; others when selected** (default) | As in [Restoring](#restoring). |
| All at launch | Every placeholder starts at once, in the background. |
| Never on its own | Every placeholder waits for **Start**. |

Also a command-line flag, `--no-restore`, that starts fresh once without
changing the setting.

### Worktree location

**Where New worktree / New workspace puts the folder**, as a pattern
using `{parent}`, `{root}`, `{repo}` and `{name}`:

| Pattern | Example |
|---|---|
| **`{parent}/{repo}.{name}`** (default) | `~/src/neoplex.w8-tabs` |
| `{parent}/{repo}.worktrees/{name}` | `~/src/neoplex.worktrees/w8-tabs` |
| `{root}/.worktrees/{name}` (inside the repo; needs an ignore entry) | `~/src/neoplex/.worktrees/w8-tabs` |
| any absolute folder using `{repo}` and `{name}` | `D:/worktrees/neoplex/w8-tabs` |

The pattern is per destination, because a container and Windows have
different folder layouts. A repo can override it with a
`neoplex.worktrees` key in its git config, or a jj config entry
(*verify* that jj accepts arbitrary keys in repo config).

## Decisions

| # | Question | Decision (2026-12-12) |
|---|---|---|
| WQ23 | Quitting the app: detach from servers Neoplex started, or stop them? (Mac #18) | **Detach from all.** Quit and resume become settings later. |
| WQ24 | Restored tabs whose server is gone: start them all at launch, or when selected? | **Only the selected tab at launch**; the others start when first selected. A setting later. |
| WQ25 | Default location for new worktrees? (Mac #17) | **Next to the main checkout**, `<parent>/<repo>.<name>`. A pattern setting later. |

## Open questions
| Does `jj workspace list` take a template, to get the exact workspace name? | **Yes** (jj 0.48): `jj workspace list -T 'name ++ "\n"'`. Still to wire up, in phase 2. |
| Is `KeyboardAcceleratorTextOverride` good enough for the menu's right-hand column? | Try it; use a custom item template if not. |
