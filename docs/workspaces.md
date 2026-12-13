# Workspaces (draft)

Status: **draft for discussion.** Nothing here is decided until it is
recorded in [open-questions.md](open-questions.md) (#16–#19).

The Windows app takes identity, restore, recents and worktrees first, in
W8b: see
[design/server-identity-and-restore.md](design/server-identity-and-restore.md).

## The idea

Every nvim is already a server. `nvim --listen <socket>` (or the socket
nvim makes for itself under `$XDG_RUNTIME_DIR`) is reachable by any
client, survives its UI going away (`:detach`), and `serverlist({info =
true})` lists its peers. Neoplex already relies on this for `:connect`,
`:restart`, `:detach`, `--server` and the server switcher (M4b, M11).

A **workspace** builds on that instead of adding a Neoplex daemon:

> A workspace is a **root directory** (often a git worktree) plus the
> **nvim server** that edits it, reachable on a **stable socket**.

Neoplex does not own the server. It starts one when needed, finds the
running ones, and attaches windows to them. Quitting Neoplex can leave
them running, and a terminal `nvim --server <socket> --remote-ui` sees
the same session. This is the "client of a server" shape from
open-questions #14, without a server of our own.

## What it adds

1. **Stable sockets.** A server Neoplex starts for a workspace listens
   on a path derived from its root, not on `nvim.<pid>.0`. So the same
   folder always maps to the same address, and "is this workspace
   running?" is just "does the socket answer?".
2. **Identity.** Each known server is shown by what it is editing, not
   by its socket name: the root's folder name, the git branch, the
   repo it belongs to. Discovery asks each server for `getcwd(-1, -1)`
   along with the `pid` and `v:useractive` it already probes.
3. **Recents.** Neoplex remembers workspaces it has opened (root, socket,
   last used, window frame), so a stopped workspace can be started again
   with one click, at the same place on screen.
4. **Worktrees.** For a git repo, the worktrees from `git worktree list
   --porcelain` are workspaces too. "New worktree…" asks for a branch,
   runs `git worktree add`, and opens a window on it with its own server.
   Working on two branches side by side becomes two windows, two
   servers and two directories, all independent.
5. **One window per server.** Opening a workspace that already has a
   window focuses that window instead of attaching a second UI (which
   would force both windows to one grid size).

## Where it shows up

- **Dock menu** (right-click the Dock icon, `applicationDockMenu(_:)`):
  - Running workspaces, most recently active first, grouped by repo.
    The ones with a window are checked. Clicking one focuses its window,
    or opens a new window attached to it.
  - Recent workspaces that are not running. Clicking starts the server
    and opens a window.
  - New Window, Open Folder…, New Worktree…
  - The list is rebuilt each time the menu opens, from
    `ServerDiscovery.scan` (it needs no attached server) plus recents.
- **Server switcher** (⇧⌘O now, in the chrome from M11): the same list,
  but picking an entry changes what *this* window is attached to
  (`:connect`), as today.
- **File › Open Recent** and the Dock's own recent items: the recents
  list.
- **Server sidebar** (concept): every server in a left sidebar, grouped
  by repo, with agent and build activity. See
  [design/sidebar.md](design/sidebar.md) and the
  [mockups](https://claude.ai/artifact/LECjU4jqFy6L4Dz2xB6dYQ).
- **CLI:** `neoplex <dir>` opens (or focuses) the workspace for that
  directory. `neoplex --server <socket>` keeps working as it does now.

## Lifecycle

| Action | Server | Window |
|--------|--------|--------|
| Open workspace, not running | started with `--listen <stable socket>`, cwd = root | new |
| Open workspace, running, no window | untouched | new, attached |
| Open workspace, running, has window | untouched | focused |
| Close window (⌘W) | **open question #18**: detach or quit | closed |
| `:detach` | keeps running | closed |
| `:q` / `:qa` | exits | closed |
| Quit Neoplex | **open question #18** | all closed |
| Remove worktree | must be stopped first (confirm) | closed |

## Not in scope

- Saving and restoring buffers and layouts (`:mksession`). The server
  staying alive covers most of it; session plugins cover the rest.
- Project detection beyond git (no `.neoplex` files for now).
- Several servers tiled inside one window. Splits and tabs come from
  nvim itself (M9c, M11).

## Depends on

- M4b (attach to a socket, `:connect`, `:detach`): done.
- M13c (multiple windows, frame saved per window).
- M11 (the switcher in the chrome) for the in-window half; the Dock
  menu does not need it.
