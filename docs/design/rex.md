# Design touch point: Rex

[Rex](https://www.superlogical.com/rex/docs) is the terminal and multiplexer
from Superlogical. Its native Mac chrome around a set of terminal panes is
the look we're aiming for. Neovim splits should feel like Rex panes.

Sources are the official docs unless marked otherwise. The main ones:

- [What's Rex](https://www.superlogical.com/rex/docs/what-is-rex): model and terms
- [Mac Settings](https://www.superlogical.com/rex/docs/reference/mac-settings): every appearance setting
- [Mac Actions](https://www.superlogical.com/rex/docs/reference/mac-actions): actions and default shortcuts
- [Config](https://www.superlogical.com/rex/docs/customize/config) and
  [Keyboard Shortcuts](https://www.superlogical.com/rex/docs/customize/keyboard-shortcuts)

The docs name settings and describe them. They give **no default values and
no pixel sizes**. Those still have to come from the app (see the checklist
at the end).

## Model and terms

| Rex term | Meaning (docs) | Neovim equivalent |
|----------|----------------|-------------------|
| Session | "a group of related work, such as one project"; keeps running with nothing looking at it | one nvim process |
| Window | "a tab within a session. It holds a layout of blocks." Not a macOS window. | tabpage |
| Block | "one pane in a window. Today a block is always a terminal." | nvim window (split) |
| Pane | the UI word for a block in the Mac settings ("Pane style", "Active Pane") | nvim window (split) |

The rest of this doc says "pane", as the Mac UI does. Sessions, windows
and blocks each have an ID that never changes and an optional label.

Rex for Mac runs a Rex server locally and is a client of it. Other
clients connect over a Unix socket, SSH or Tailscale. See open question 14.

## The look, setting by setting

All of these live in Settings > Interface unless noted.

### Panes are surfaces with spacing

- **Pane style:** "Comfortable or Compact pane surfaces and spacing."
  Panes are cards (surfaces) with a gap between them, not text separated
  by a line. Compact is a tighter version of the same thing.
- **Padding X:** space left and right of the terminal text.
- **Padding Y:** space below the text, and above it when pane headers are
  hidden.
- **Fill with program colors:** "Let a full-screen program color the
  padding": Off, Automatic or Always. A full-screen program like nvim then
  fills its pane edge to edge in its own background. **Include pane
  header** extends that color to the header.
- **Rounded corners:** the docs only mention rounded corners for text
  selection. Pane corner radius isn't documented. Check the app.

### Pane headers

- **Pane header behavior:** Always show, Show on hover, or Hidden.
  Reveal Pane Header is `alt+shift+cmd+t`.
- The docs don't describe what the header contains beyond a title
  (there is a Rename Pane action).

### Focus

- **Highlight active pane edges:** the edges of the focused pane light up
  and follow focus.
- **Highlight color:** the accent, a terminal palette color, or the
  terminal text color. **Highlight opacity** sets its strength.
- **Animate active pane highlight:** fade, move (slides to the new pane)
  or instant.
- **Inactive panes**, two separate knobs:
  - **Content opacity:** how opaque the text of unfocused panes draws.
  - **Surface opacity:** how strongly the card behind unfocused panes
    draws.
- **Focus follows mouse:** focus a pane by hovering, without clicking.
  Default not stated.

### Toolbar and tabs

- **Toolbar layout:** the toolbar and its tabs go Above or Below the
  panes, or on the Left or Right of the window (vertical tabs in a
  sidebar). Toggle Toolbar Layout is `shift+cmd+s`.
- **Toolbar behavior:** Always show, Show on hover, or Hidden until
  Reveal Toolbar (`alt+cmd+t`).
- **Tab icons:** up to three pane icons per vertical tab, five per
  horizontal tab. **Use color for tab icons:** Always, For active panes,
  For active tabs, Never.
- **Tabs fill available space** (horizontal only). **Sidebar text size**
  (vertical only). Toggle Sidebar is `cmd+/`.
- **Show activity in tabs:** working dots, progress pies, and
  needs-attention dots and messages. Categories are Working, Blocked,
  Error and Done. **Animate blocked tabs** bounces the icon and scrolls
  the message. Unfocused tabs show a spinner while working, and the
  session picker marks sessions with done or blocked tasks. Programs
  report state with OSC 7501, the
  [Program Status Protocol](https://www.superlogical.com/rex/docs/build/program-status)
  (`idle`, `working`, `done`, `blocked`, `error`, plus 0–100 progress).

### Window materials

- **Color scheme:** Auto (follows the system), Light, Dark.
- **Interface style:** Glass or Classic materials.
- **Tint with theme:** interface surfaces take the theme's colors.
- **Specular highlights:** "ambient light at the edge of tabs, panes and
  windows", or off.
- **Advanced (Developer Mode only):** Window transparency ("the desktop
  shows through window and pane backgrounds while their edges stay"),
  Background blur (sharp to twice the system blur), Background saturation,
  Background brightness, Use system appearance when inactive.
- **Themes:** a light theme and a dark theme, picked by appearance.
  Ghostty and iTerm palettes can be imported.
- Titlebar and traffic-light placement aren't described. Check the app.

### Motion

- **Animation style:** Snappy, Natural or Off. Covers pane motion, the
  active border and the sidebar. Forced off when Reduce Motion is on.
- **Smooth terminal resizing:** text reflows on the same frame the pane
  changes size.
- **Zoom pane:** `shift+cmd+enter`, or spread two fingers on the trackpad
  (pinch to restore).
- **Float pane:** `alt+cmd+enter`.

### Setting keys

Each setting has an action key, useful when reading Rex config or naming
Neoplex options to match:

| Setting | Key |
|---------|-----|
| Pane style | `client.setting.interface.panes.density` |
| Pane header behavior | `client.setting.interface.panes.headers` |
| Padding X / Y | `client.setting.interface.pane_padding.horizontal` / `.vertical` |
| Highlight active pane edges | `client.setting.interface.active_panes.active_border` |
| Inactive content / surface opacity | `client.setting.interface.inactive_panes.content_opacity` / `.surface_opacity` |
| Toolbar layout / behavior | `client.setting.interface.toolbar.layout` / `.auto_hide_toolbar` |
| Autobalance splits | `client.setting.interface.splits_focus.autobalance` |
| Animation style | `client.setting.interface.animation.style` |
| Smooth terminal resizing | `client.setting.terminal.resizing.smooth` |

Appearance is set in the app, not in `init.lua`. Today `init.lua` holds
key bindings, custom actions and Resume Rules only.

### Layout actions

| Action | Default key | Notes |
|--------|-------------|-------|
| Split right / down | `cmd+d` / `shift+cmd+d` | also `shift+cmd+right` / `down` |
| Split best fit | `cmd+enter` | picks the direction |
| Focus next / previous | `cmd+]` / `cmd+[` | |
| Focus by direction | `alt+cmd+arrow` | |
| Move pane | `alt+shift+cmd+arrow` | |
| Resize pane | none | `pane.resize`, default step 5% of the split |
| Balance splits | none | **Autobalance splits** setting evens panes on open/close, "keeping dividers you drag" |
| Close | `cmd+w` | focused pane, else tab, else window |

Dividers can be dragged with the mouse (implied by Autobalance).

## What this means for Neoplex

| Rex | Neoplex | Protocol source |
|-----|---------|-----------------|
| Pane surface (card) | one layer per nvim window | `ext_multigrid`: `win_pos` |
| Spacing between panes, Pane style | gap drawn in nvim's separator cell, plus pixel padding | `win_pos` geometry; hide `fillchars` `vert`/`horiz` |
| Padding X / Y | pixel inset of each grid inside its card | GUI only |
| Fill with program colors | padding uses the window's `Normal` background | `default_colors_set`, `hl_attr_define` |
| Pane header (always / hover / hidden) | `winbar`, or a native header | native header needs plugin data (like M12) |
| Active pane edge highlight | native border on the current window's card | current grid from `grid_cursor_goto`, or `nvim_get_current_win` |
| Inactive content / surface opacity | layer alpha on non-current grids | GUI only; independent of `NormalNC` |
| Tabs and toolbar position | tabpages | `ext_tabline` (M11) |
| Activity dots in tabs | out of scope for v1 | nothing in the UI protocol maps to it |
| Zoom pane | `<C-w>|` `<C-w>_`, or a GUI-only zoom of one grid | GUI zoom would need `nvim_ui_try_resize_grid` |
| Float pane | nvim floats | `win_float_pos` |
| Detached server | `nvim --listen` + reattach | open question 14 |

### Decisions this settles

1. **Panes are cards with gaps, not text with separator lines.** M9c draws
   each window grid as a rounded surface. Nvim's separator characters are
   hidden; the separator cell becomes the gap.
2. **Focus shows two ways:** an edge highlight on the current pane, and
   lower opacity for the content and surface of the others. Both are
   settings, so Neoplex should make them options too, not hard-code them.
3. **Padding is inside the card.** Each grid is drawn inset by Padding X
   and Padding Y within its pane. Nvim still lays out in whole cells; the
   padding comes out of extra pixels the GUI adds per pane, not from cells.
4. **The padding follows the program.** Nvim is always a full-screen
   program, so "fill with program colors" means the padding takes the
   window's `Normal` background and the colorscheme runs edge to edge in
   each pane. Make this the default; Rex's own default isn't documented.
5. **Glass versus Classic** is a window-material choice (M8). Start with
   one: Glass, using `NSVisualEffectView` behind translucent cards.
6. **Motion has a style setting and respects Reduce Motion.** Every
   Neoplex animation (cursor, focus highlight, scroll, resize) should go
   through one setting and turn off with
   `NSWorkspace.accessibilityDisplayShouldReduceMotion`.

### The layout constraint

Neovim owns the layout, in whole cells. The one-cell vertical separator is
about one cell wide, which is roughly the size of a Comfortable gap, so
vertical splits fit naturally. Horizontal splits have no separator row:
the statusline of the upper window sits between them (or nothing, with
`laststatus=3`). Options:

- **(a)** Draw the gap inside the statusline row and render the statusline
  natively (ties into M12).
- **(b)** Give each pane extra pixel padding on all sides, so the GUI
  window is a few pixels larger than `cols × cell width`. Nvim never sees
  it. Grid sizes are computed from the window size minus padding per
  pane, which changes as splits change.
- **(c)** Accept a gap only where nvim leaves a cell.

Recommended: (b) for padding and (a) for horizontal gaps. Confirm against
the app's measurements.

## Still to capture from the app

The docs don't give these. Put screenshots in `docs/design/rex/` and note
measurements.

- [ ] Defaults for every setting above, especially Pane style, Padding X/Y,
      inactive opacities, highlight color and opacity, toolbar layout,
      animation style, interface style.
- [ ] Pixel sizes: gap between panes (Comfortable and Compact), padding,
      pane corner radius, highlight width.
- [ ] Pane header: height, contents, font.
- [ ] Titlebar: traffic-light placement, how it combines with the toolbar
      when the toolbar is Above, Left or Hidden.
- [ ] Glass versus Classic, side by side, light and dark.
- [ ] Specular highlight: what it looks like on a pane edge.
- [ ] Animation timing for split, close, focus move, zoom.
- [ ] Divider drag: hover cursor and hit area.
