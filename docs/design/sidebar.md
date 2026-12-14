# Concept: server sidebar

Status: **concept for discussion.** It builds on the
[workspaces draft](../workspaces.md) (M14) and the
[Rex touch point](rex.md).

**Mockups:** [Neoplex server sidebar concept](https://claude.ai/artifact/LECjU4jqFy6L4Dz2xB6dYQ), a design canvas
with three boards: the window with the sidebar (clickable), row anatomy
and states, and where each field comes from.

A left sidebar in each window lists every Neovim server Neoplex knows
about, grouped by the repo its cwd belongs to, with the processes running
inside each server (agents, builds) shown as state glyphs. It takes ideas
from Rex (vertical tabs, activity dots) and herdr (agent state rolled up
in the sidebar), but uses only what a Neovim server can tell a client.

## Layout

```
 ● ● ●                       ▢  +
 [ Filter                   ⌘F ]
 Repositories                  3
 › jj neoplex  ~/src
     ● default         main        ✳ ◔
     ● sidebar-concept claude/sid… ✳ (1)
       m9-multigrid    m9               (stopped, italic)
 › git dotfiles ~/.config     ● 2       (collapsed: rollup)
 › git api-server ~/work
     ○ main            main        !
     ○ fix-auth        fix-auth    ✓
 Other servers
     ○ Downloads       ~/Downloads
     ○ nvim.48213.0
 Remote
       devbox          ssh
 ──────────────────────────────────
 Activity  neoplex / default
   ✳ Claude      working   tab 3
   ⚒ swift build ▰▰▰▱ 63%  tab 3
   › swift test  done      job
```

- **Two levels at most:** repo → workspace. Nothing nests under a
  workspace row.
- **Sections:** *Repositories* (cwd is inside a git or jj repo, every
  worktree or jj workspace under one header), *Other servers* (cwd in no
  repo, or no cwd reported: labelled by folder or socket name), *Remote*
  (SSH hosts, as `:connect` lists them).
- **Processes** are glyphs on the row (at most three, agents first,
  tinted by state) and a list in the **Activity pane** at the bottom of
  the sidebar for the selected server. Clicking an Activity row jumps to
  that terminal's tab.

## Row anatomy

1. **Window dot:** filled = has a Neoplex window (accent when it is this
   one); ring = running with no window; none and italic label = stopped,
   from recents.
2. **Workspace label:** the worktree or jj workspace name; the main
   checkout shows `default` (jj) or its folder name (git).
3. **Ref chip:** branch, jj bookmark, or short change id. In Other
   servers it shows the shortened cwd.
4. **Activity glyphs:** Working (spinner, or a pie with progress), Blocked,
   Error, Done. Idle draws nothing.
5. **Attention badge:** count of blocked processes. A collapsed repo
   header rolls it up.

## Data sources (Neovim constraints)

| Field | Source | Constraint |
|-------|--------|------------|
| Servers | `serverlist({info = true})`, else the socket scan in `ServerDiscovery` | exists (M4b) |
| cwd | `getcwd(-1, -1)` in the connect snapshot, then `DirChanged` | global cwd decides the group; `:tcd` ignored |
| Repo | `jj workspace root` / `.jj/repo`, else `git rev-parse --show-toplevel --git-common-dir`, run by Neoplex and cached | the common dir is the repo's identity; colocated repos count as jj |
| Worktree label | `jj workspace list`, `git worktree list --porcelain` | "worker" is a configurable path/branch heuristic |
| Ref | `git symbolic-ref --short HEAD`; jj bookmarks on `@`, else change id | refreshed on FSEvents, not a timer; see [cwd and VCS](vcs-cwd.md) |
| Window | Neoplex's own window ↔ socket map | no RPC |
| Processes | `nvim_list_chans()`: `pty` + `buffer` = terminal, `argv` = program; `jobstart` jobs too | `vim.system()` and `:make` are invisible |
| State | `TermClose` exit code, `b:term_title`, `TermRequest` (OSC sequences) | without neoplex.nvim (M12): running/exited only; see [OSC status](osc-status.md) |
| Agent state | Claude Code hooks call `nvim --server "$NVIM" --remote-expr …` | explicit beats parsing; title parsing is the fallback |
| Order | `v:useractive` | stable order inside a repo |
| Stopped | Neoplex recents (M14) | — |

**Push from every connected server, no poll.** A window can be connected
to several servers, and pushing only needs an open RPC channel, not a UI
attach. On connect, Neoplex sends one `nvim_exec_lua` that installs its
autocommands (`TermRequest`, `TermOpen`/`TermClose`, `DirChanged`) and
returns a snapshot: cwd, channels, and the last state each handler saved
in `b:` variables. From then on the server pushes changes with
`rpcnotify`. A reconnect is treated as a first connect: reinstall, take a
new snapshot, since anything pushed while the connection was down is lost.

Servers Neoplex has discovered but is not connected to show only what
discovery gives (socket, and cwd if `serverlist({info = true})` has it),
with no live state. Later the plugin (M12) can `sockconnect` back to
Neoplex and push from startup.

## Interactions

| Input | Action |
|-------|--------|
| Click | open in this window (`:connect`), or focus its window if it has one |
| ⌘-click | open in a new window |
| ⌃⌘S | show or hide the sidebar |
| ⌘1–⌘9 | first nine workspaces |
| ⌥⌘↑ / ⌥⌘↓ | previous / next server needing attention |
| Right-click | New Worktree…, Reveal in Finder, Copy Socket Path, Attach in Terminal, Stop Server…, Remove Worktree… |
| Drop a folder | open it as a workspace |

## macOS polish

Full-height sidebar under the traffic lights with the sidebar material;
`NSOutlineView` in source-list style, rows sized by System Settings ›
Sidebar icon size; section headers with Hide on hover; accent selection
when key, grey when not; Mail-style badges; one notification and one Dock
bounce when something becomes blocked; motion through the app's animation
setting, off under Reduce Motion.

## Open questions

- **Decided 2026-12-14 (Windows):** with this sidebar on, nvim's tabpages
  stay in a horizontal bar on top of the editing surface, so the left
  belongs to the sidebar.
- Click to switch this window (browser-tab feel) versus "one window per
  server" from the workspaces draft: the concept does both (switch, or
  focus the window that already has it). Confirm.
- Which "worker" layouts to recognise out of the box.
- Should Neoplex open a plain RPC connection (no UI attach) to every
  discovered server so they all show live state, or only to ones the user
  opened? Cost with many servers.
