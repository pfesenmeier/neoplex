# Concept: working directory and version control info

Status: **brainstorm for discussion.** It feeds the **cwd**, **Repo**,
**Worktree label** and **Ref** rows of the
[server sidebar](sidebar.md#data-sources-neovim-constraints), the
identity part of the [workspaces draft](../workspaces.md), and the window
title. Companion to [program status over OSC](osc-status.md).

On Windows, asking nvim (idea 10) is the main path, since containers and
SSH servers have files Windows can't read: see
[server-identity-and-restore.md](server-identity-and-restore.md).

The question: how does Neoplex learn each server's working directory,
which repo and worktree it belongs to, and the branch or jj change it is
on, using stock Neovim or a few lines of config?

> **Verify before building.** Nothing here has been tried yet. Neovim
> versions and CLI flags are from memory; check them before relying on
> them.

Already in the code: `chdir` is parsed
(`Sources/NeoplexCore/Redraw/RedrawEvent.swift`) but ignored by the model
(`Sources/NeoplexCore/Model/Model.swift`).

## Working directory

### 1. The `chdir` UI event

A stock UI event, believed to arrive at attach and whenever the
*effective* cwd changes, which includes moving into a window with its own
`:lcd` or `:tcd`. Free and pushed: the first step for the attached
server. Because it follows the current window, it suits the window title
but is noisy for grouping.

### 2. Pick the scope in the probe

For servers that are not attached, the sidebar probe already calls
`getcwd(-1, -1)` (global). Also return `getcwd(-1, 0)` (current tab) and
`getcwd()` (current window) in the same `nvim_exec_lua`, and decide later
which one groups.

### 3. Ask macOS, not nvim

`proc_pidinfo(pid, PROC_PIDVNODEPATHINFO)` returns any process's cwd
without RPC. `serverlist({info = true})` already gives the pid. Works when
a server is busy or hung, or its socket is gone but the process lives.

Applied to terminal children (`jobpid(chan)` for the `pty` channels in
`nvim_list_chans()`), the same call gives each terminal's cwd **without
OSC 7**. That covers an agent working in a different worktree from its
server, which is a useful sidebar signal.

### 4. Root, not cwd

The cwd is often `~` or a subfolder. Stock ways to find the real root:

- `vim.fs.root(0, { '.jj', '.git' })` (0.10+), from the current buffer
- `vim.lsp.get_clients({ bufnr = 0 })[1].root_dir`
- the buffer's own path (`nvim_buf_get_name`), for editing `~/.config`
  from a project server

Return root alongside cwd; Neoplex decides which names the workspace.

### 5. `DirChanged` push (config snippet)

```vim
autocmd DirChanged * call rpcnotify(g:neoplex_chan, 'neoplex_cwd', v:event)
```

Carries the scope (`global`, `tabpage`, `window`), which `chdir` does
not. With the injection approach from [osc-status.md](osc-status.md)
(Neoplex installs the autocmd at attach) it needs no user config.

### 6. Title and proxy icon

`set title titlestring=%{getcwd()}` puts the cwd in the stock `set_title`
event. More useful: set the window's `representedURL` from the cwd, which
gives the macOS proxy icon (⌘-click for the path, drag to Finder) with no
config at all.

## Version control

### 7. Read files, no process

Most identity is plain files:

| Repo kind | File | Gives |
|-----------|------|-------|
| git checkout | `.git/HEAD` = `ref: refs/heads/main` | branch, or detached |
| git worktree | `.git` is a file, `gitdir: …`; that dir has `commondir` | worktree dir; common dir = repo identity |
| jj, default workspace | `.jj/repo/` is a directory | repo identity |
| jj, other workspace | `.jj/repo` is a file pointing at the repo | repo identity, workspace |

Enough for grouping and the branch name, in microseconds.

### 8. One lock-free subprocess for the rest

- **git:** `git --no-optional-locks status --porcelain=v2 --branch` gives
  branch, upstream, ahead/behind and dirty in one call, without fighting
  the user's git over `index.lock`.
- **jj:** `jj log -r @ --no-graph --ignore-working-copy -T '…'` gives
  bookmarks, change id, and empty or conflicted state.
  `--ignore-working-copy` matters: without it every poll snapshots the
  working copy and takes jj's lock.
- **Big repos:** skip dirty, or use `-uno`.

### 9. Refresh on FSEvents, not a timer

- **git:** `HEAD` in the worktree's gitdir; `refs/` and `index` in the
  common dir.
- **jj:** `.jj/repo/op_heads/`, which changes on every operation.

Debounce, and watch only repos the sidebar is showing.

### 10. Remote servers run it themselves

For `ssh://` servers Neoplex cannot read files or run git locally. Run the
same commands on the server: `nvim_exec_lua` with
`vim.system({ 'git', … }, { cwd = root }):wait()`. The same path works
locally, so it is also the universal fallback.

### 11. Use plugins that already know

The probe reads these when present:

| Plugin | Data |
|--------|------|
| gitsigns | `vim.g.gitsigns_head`, `b:gitsigns_status_dict` (added, changed, removed) |
| fugitive | `FugitiveHead()` |
| mini.git | `b:minigit_summary` |

No-cost and push-like for users who have them. Their events
(`User GitSignsUpdate`, `User FugitiveChanged`) can also trigger a
`rpcnotify` (the config-snippet path again).

### 12. OSC from the shell prompt

A prompt (starship, a zsh hook) in `:terminal` can emit OSC 7 for cwd, or
a custom OSC with the branch, caught by `TermRequest` as in
[osc-status.md](osc-status.md). But 3 + 7 give the same per-terminal
result without asking anyone to change their prompt.

## Gaps

- **Symlinks:** realpath everything, or the same repo appears twice.
- **Colocated jj + git:** treat as jj, as the sidebar doc says. Git HEAD
  is detached there; show bookmarks, not HEAD.
- **Network volumes and huge monorepos:** status is slow. Time out and
  fall back to branch only.
- **`:tcd` per tab:** one server can span several repos. Does tab cwd ever
  split a sidebar row?
- **Sandboxing:** an App Store sandbox would break `proc_pidinfo` on other
  processes and reading arbitrary `.git` folders.

## Recommendation

**cwd:** the `chdir` event for the attached window's title and proxy
icon; the probe returning global, tab and root cwd for the rest;
`proc_pidinfo` for terminal children and for servers that do not answer.

**VCS:** Neoplex reads `.git` and `.jj` files for identity and branch,
runs one lock-free subprocess for dirty and ahead/behind, refreshes on
debounced FSEvents, and runs the same commands through `vim.system` for
remote servers. Plugin variables are a bonus when present. None of this
needs user config.

## Open questions

- Does `chdir` fire at attach and on window switches with a local cwd in
  0.13?
- Group the sidebar by global cwd or by root (idea 4)?
- Is `proc_pidinfo` on terminal children reliable enough to replace OSC 7?
- Dirty-state cost on large repos: always, on demand, or off by default?
