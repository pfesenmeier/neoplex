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

## Measured from the app (2026-12-10)

Captured from Rex for Mac on this machine with computer use. Screenshots
are in `docs/design/rex/` on the local-only `screenshots` bookmark (they show a username and host
name, so they are never pushed). The values below are the **current** settings here.
Rex has no "reset to defaults" button to tell them apart from defaults, but
the install is fresh (one session, one tab), so most are likely defaults.
Sizes are in points, read from 2x captures; expect ±1 pt.

### Settings as found

| Setting | Value |
|---------|-------|
| Color scheme | Dark (Auto, Light, Dark) |
| Interface style | Glass (Classic, Glass) |
| Tint with theme | On |
| Toolbar layout / behavior | Below / Always show |
| Pane style | Comfortable |
| Pane header behavior | Always show |
| Padding, "Minimum size" | 10 horizontal, 6 vertical |
| Fill with program colors | Automatic |
| Include pane header | On |
| Highlight active pane edges | Off |
| Inactive content / surface opacity | 70% / 70% |
| Autobalance splits / Focus follows mouse | On / Off |
| Animation style | Snappy (Snappy, Natural, Off) |
| Developer Mode (transparency, blur, ...) | Off, so those settings are hidden |

Padding is labelled **Minimum size**: the padding is at least this, and
grows to absorb the leftover pixels when the pane isn't a whole number of
cells. That is option (b) in "The layout constraint" above.

### Window and panes (Glass, dark), 1146×738 window

Screenshots: `rex/window-dark-glass.jpg` and `rex/gap-dark-glass-2x.jpg`.

- **No titlebar.** The window is full-size content. The traffic lights sit
  inside the **first pane's header**: buttons at x = 17, 40, 63 (16 pt
  each, 23 pt apart), centered at y = 25, which is the header's center.
- **Window frame:** an 8 pt margin around the panes on left, top and right.
  In Glass dark it is a flat dark gray (#27282A here), lighter than the
  terminal background.
- **Gap between panes:** 8 pt, same as the frame margin.
- **Pane card:** corner radius about 11 pt (10–12). Edge is a hairline
  (1 px at 2x) darker than both card and frame (about #0C0D0F).
- **Focused pane** draws the theme background (#171B1E) and a soft drop
  shadow, about 10 pt, visible below it on the frame.
- **Unfocused pane** surface is lighter (#1E1F21), the theme background at
  70% surface opacity over the frame; its text is dimmer (70% content
  opacity).
- **Pane header:** 36 pt tall (card top 8, text area from y = 44). Shows a
  `>_` icon and the title ("zsh ~") in the system font about 13 pt, at
  x ≈ 100 (after the traffic lights) or x ≈ 12 in other panes. Buttons on
  the right: Split Right, Split Down, Float Pane, Zoom Pane, Close Pane,
  22 pt each, 24 pt apart, the last ending 7 pt from the card edge. The
  header has the pane's background (Include pane header is on).
- **Text inset:** 10 pt from the card's left edge, starting right under the
  header.
- **Toolbar (Below):** 46 pt from the bottom of the panes to the window
  bottom, same frame color. Left: session picker (icon and name, 116×34).
  Then tabs as pills, 32 pt tall, about 242 pt wide, radius = half the
  height, fill a little lighter than the frame (#313234). Right: Activity,
  Command Palette, New Tab icon buttons (36×32).

### Classic versus Glass

Screenshots: `rex/window-dark-classic.jpg`, `rex/gap-dark-classic-2x.jpg` and
`rex/window-light-glass.jpg`.

| | Glass | Classic |
|---|---|---|
| Frame | gray, lighter than the panes | the theme background, a little darker (#101417 vs #13171A) |
| Pane edge | dark hairline, focused pane has a shadow | light hairline (about white at 12%), no shadow |
| Unfocused surface | visibly lighter | nearly the same as focused |
| Geometry | 8 pt margin and gap, ~11 pt radius | identical |

Light Glass is the same layout: near-white frame, white cards, light gray
toolbar pills. Neither style shows the desktop through the window with
Developer Mode off, so "Glass" here is the look of the surfaces, not
window transparency.

### Not captured

- **Specular highlights** and the transparency, blur, saturation and
  brightness settings need Developer Mode, which wasn't turned on.
- **Active pane edge highlight:** the switch didn't respond to a
  background click, so its width and color aren't measured. It's pane
  chrome (M9c) anyway.
- **Animation timing** for split, close, focus and zoom. A split animates
  (the new pane slides in from the right) and takes under a second;
  nothing finer than that.
- **Compact** pane style, header on hover, and the divider drag cursor and
  hit area.
- **Toolbar Above / Left / Right** and how it combines with the traffic
  lights.
- **Window corner radius:** looks like the system's; not measured.

## Still to capture from the app

What the section above left open. Put screenshots in `docs/design/rex/`, on
the local-only `screenshots` bookmark, not in a commit that gets pushed.

- [x] Defaults for every setting above (as found on a fresh install).
- [x] Pixel sizes: gap, padding, pane corner radius. Highlight width is
      still open.
- [x] Pane header: height, contents, font.
- [ ] Titlebar: traffic-light placement is captured (inside the first
      pane's header, toolbar Below); Above, Left and Hidden aren't.
- [x] Glass versus Classic, side by side, dark; light Glass.
- [ ] Specular highlight (needs Developer Mode).
- [ ] Animation timing for split, close, focus move, zoom.
- [ ] Divider drag: hover cursor and hit area.
