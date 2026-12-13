# Concept: program status over OSC

Status: **brainstorm for discussion.** It feeds the **State** and **Agent
state** rows of the [server sidebar](sidebar.md#data-sources-neovim-constraints)
and the activity dots from the [Rex touch point](rex.md).

The question: how does a program running in a Neovim `:terminal` (a build,
a test run, an agent) tell Neoplex it is working, blocked, done or
failed, using stock Neovim or a few lines of config, before
`neoplex.nvim` (M12) exists?

> **Verify before building.** Nothing here has been tried against a
> running nvim yet. APIs marked (0.12+) are from memory; check `:h` for
> each before relying on it.

## Where the bytes arrive

A program in `:terminal` writes an OSC sequence. libvterm parses it, and
sequences it does not handle itself fire **`TermRequest`** in that
terminal's buffer. The sequence is in `ev.data.sequence` (0.11+, where
`ev.data` is a table; earlier it was a string, also in `v:termrequest`).
Everything below starts from that event and differs only in how the data
leaves nvim.

## A. Nothing in the user's config

### 1. Neoplex injects the handler on connect

When Neoplex connects to a server (a window can be connected to several),
it sends one `nvim_exec_lua` that creates an augroup (`clear = true`, so
re-running is harmless) with a `TermRequest` handler that pushes to
Neoplex's channel. Pushing needs only the RPC channel, not a UI attach.
Re-run on every reconnect (`:restart`, `:connect`). Zero user config, and
the Lua is versioned with Neoplex.

```lua
-- sent by Neoplex as nvim_exec_lua(code, { chan })
local chan = ...
local g = vim.api.nvim_create_augroup('neoplex_osc', { clear = true })
vim.api.nvim_create_autocmd('TermRequest', { group = g, callback = function(ev)
  local seq = type(ev.data) == 'table' and ev.data.sequence or ev.data
  if seq:match('^\027%]9;4;') or seq:match('^\027%]7501;')
     or seq:match('^\027%]777;') or seq:match('^\027%]133;') then
    vim.b[ev.buf].neoplex_osc = seq                 -- for the snapshot (idea 6)
    pcall(vim.rpcnotify, chan, 'neoplex_osc', ev.buf, seq)
  end
end })
```

**Gap:** servers Neoplex is not connected to get no handler and show no
live state. Anything printed before the handler is installed is lost,
apart from what the snapshot (idea 6) can recover.

### 2. What nvim tracks anyway

`b:term_title` (OSC 0/2), the `TermClose` exit code (`v:event.status`),
and argv from `nvim_list_chans()`. This is the sidebar's "running/exited
only" fallback. Titles carry more than they seem: many tools, Claude Code
included, put a spinner or state in the title. Title parsing is the last
resort.

### 3. Native progress messages (0.12+)

`nvim_echo(chunks, true, { kind = 'progress', status = 'running' |
'success' | 'failed', percent = n, title = … })` is nvim's own progress
model, and the built-in LSP client reports through it. With `ext_messages`
these arrive as `msg_show` with kind `progress` and an id. Not a source of
terminal OSCs, but a good destination for them (idea 9).

## B. A few lines of init.lua

### 4. `rpcnotify` from the user's config

The handler from idea 1, in `init.lua`. It runs on every server from
startup, including ones Neoplex has not met yet, so nothing is lost
before injection. Find the UI channel with `nvim_list_uis()` (its `chan`
field, filtered by the client info Neoplex sets with
`nvim_set_client_info`), or broadcast with `rpcnotify(0, …)`.

### 5. `nvim_ui_send` passthrough (0.12+)

Re-emit the raw sequence to the UIs: `vim.api.nvim_ui_send(seq ..
'\027\\')`. The TUI writes it to its host terminal, so the same snippet
gives Ghostty or iTerm progress for nvim in a terminal, and Neoplex
parses the raw bytes with one OSC parser. Works through `--remote-ui`.
Downsides: untyped, and no buffer id unless one is encoded in. Check
whether `sequence` still includes its terminator.

### 6. State in buffer variables, read on connect

The handler also sets `b:neoplex_status = { state, percent, msg, t }`.
Push only reports changes, so a build already running when Neoplex
connects would show nothing until its next update. The `nvim_exec_lua`
that installs the handler reads these variables back in the same call
as a snapshot, and again after every reconnect, since pushes are lost
while the connection is down. One read per connect, no timer. Combine
with 1 or 4: with 4 the variables are set from startup, so the snapshot
covers everything since the server started.

### 7. `iconstring` as a side channel (hack)

Setting `'iconstring'` sends the stock `set_icon` UI event to every
attached UI. A one-line `autocmd TermRequest … let &iconstring = …` needs
no RPC at all. One slot per server, last writer wins, and other plugins
may use it. Listed as the smallest possible snippet, not a recommendation.

## C. Getting programs to emit OSC

### 8. Sequences to recognise

| Sequence | Meaning | Sidebar state |
|----------|---------|---------------|
| `OSC 9;4;st;pct` | ConEmu / Windows Terminal progress, now in Ghostty, systemd, winget | 0 clear → Idle, 1 → Working + %, 2 → Error, 3 → Working (spinner), 4 → Blocked |
| `OSC 7501;…` | Rex's [Program Status Protocol](https://www.superlogical.com/rex/docs/build/program-status) | `idle`, `working`, `done`, `blocked`, `error`, 0–100 |
| `OSC 777;notify;…`, `OSC 9;msg` | desktop notification | Blocked, with message |
| `OSC 133;D;exit` | shell integration, command finished | exit 0 → Done, else Error |
| `OSC 7;file://…` | cwd | per-terminal label |

Check whether nvim's own OSC 133 handling (prompt jumps, 0.11+) still
lets `TermRequest` see it.

### 9. Normalise into native progress

In the handler, turn OSC 9;4 and OSC 7501 into `nvim_echo(…, { kind =
'progress', id = 'term' .. buf, … })`. Neoplex then has one progress
model shared with LSP, and if the 0.12 TUI emits OSC 9;4 for progress
messages, `--remote-ui` terminals show it too. A candidate for M12.

### 10. Agent hooks print OSC

Instead of `nvim --server "$NVIM" --remote-expr …`, a Claude Code hook
runs `printf '\e]7501;blocked\e\\' > /dev/tty`. It lands in `TermRequest`
like any other program, so agents and builds share one path, and the same
hook works in Ghostty or Rex without Neoplex. Check that hooks have the
pty as their controlling terminal.

### 11. Shell wrappers

For tools that emit nothing: a `with-status` shell function that emits
`7501;working`, runs the command, then `done` or `error` from `$?`. Or
rely on OSC 133 from shell integration for every command.

## Gaps

- `vim.system()` and `:make` have no pty, so no OSC. Only an explicit
  `nvim_echo` progress message reaches them.
- Sequences libvterm handles itself (titles, possibly OSC 52 and colour
  queries) may never fire `TermRequest`.
- BEL in a terminal buffer fires no autocmd, so bell-only agent
  notifications are lost.
- Anything printed before a handler is installed is lost, except the
  latest state if 4 is in use (favours 4 over 1).
- Servers Neoplex is not connected to show no live state.
- Progress bars can emit dozens of OSC 9;4 a second. Throttle in Lua
  before `rpcnotify`.

## Recommendation

**1 + 6, push only:** Neoplex injects the handler on every connect and
reconnect, and reads the `b:` variables back in the same call as a
snapshot. After that the handler pushes every change with `rpcnotify`.
No polling: only changes that happen while connected are reported live.
Zero config. Publish the same snippet as an optional `init.lua` block (4)
for people who want state recorded from server start, so the snapshot
covers what happened before Neoplex connected. Normalise OSC 9;4, 7501, 777 and 133 into the
sidebar's five states, and put 9 on M12's list.

## Open questions

- Exact `TermRequest` payload across 0.11–0.13: terminator included?
  Which OSCs are swallowed by libvterm?
- Does `rpcnotify(0, …)` reach a UI channel with no subscription in 0.13?
- Connect (RPC only, no UI attach) and inject into every discovered
  server, or only ones the user opened from Neoplex? See the
  [sidebar](sidebar.md#data-sources-neovim-constraints).
- Should Neoplex also speak OSC 7501 outward (e.g. via `nvim_ui_send` from
  the TUI side) so a `--remote-ui` terminal shows the same state?
