# Design touch point: Rex

[Rex](https://terminaltrove.com/terminals/rex-terminal/) is the macOS
terminal from Superlogical. Its native Mac chrome around a set of terminal
panes is the look we're aiming for. Neovim splits should feel like Rex
panes.

## What we know (from public write-ups, not yet checked against the app)

- A native app written in Swift, not a web wrapper. Native panes and tabs.
  The tab bar is at the top by default and can move to the left or right.
  ([flaviocopes.com](https://flaviocopes.com/rex/),
  [terminaltrove.com](https://terminaltrove.com/terminals/rex-terminal/))
- Split panes are the core feature.
  ([kunalganglani.com](https://www.kunalganglani.com/blog/rex-terminal-ai-agent-multiplexer))
- Client/server: a background server owns the shells, and the Mac app is a
  client, so sessions survive closing the app.
  ([flaviocopes.com](https://flaviocopes.com/rex/),
  [mindstudio.ai](https://www.mindstudio.ai/blog/rex-terminal-mitchell-hashimoto/))

## What to capture from the app (TODO)

Put screenshots in `docs/design/rex/`. Note measurements where you can.

- [ ] Pane edges: border, gap or both? Width, color, rounded corners?
- [ ] Focused pane versus unfocused: accent, dimming, shadow?
- [ ] Pane headers or titles: present? What do they show?
- [ ] Gap and background between panes, and window padding.
- [ ] Tab bar: style, height, active-tab treatment, top versus side.
- [ ] Titlebar: transparent? traffic-light placement? blur or vibrancy?
- [ ] Animations: split, close, focus change, resize.
- [ ] Light and dark appearance, and how terminal themes affect the chrome.
- [ ] Anything that feels "Mac" that we'd otherwise miss: context menus,
      drag to rearrange panes, hover states.

## How it maps to Neovim

| Rex | Neoplex | Protocol source |
|-----|---------|-----------------|
| Pane | Neovim window (split) | `ext_multigrid`: one grid per window, `win_pos` |
| Gap or border between panes | the separator column/row nvim reserves | `win_pos` geometry; hide `fillchars` `vert`/`horiz` and draw chrome inside that cell |
| Pane header | `winbar`, or a native header | native header needs plugin data (like M12) |
| Pane footer / status | per-window statusline | M12 protocol |
| Focused pane | current window | `win_viewport`/`grid_cursor_goto` grid, or `nvim_get_current_win` |
| Tabs | tabpages | `ext_tabline` (M11) |
| Detached server | `nvim --listen` + reattach | open question 14 |

**Constraint:** Neovim owns the layout, in whole cells. Pane chrome has to
fit in the space nvim reserves: the one-cell separator between splits, and
the winbar/statusline rows. For wider gaps, either grow the cell-to-pixel
mapping at pane edges (draw each grid offset by a few pixels and leave
padding) or accept a one-cell gap. Decide once screenshots exist.
