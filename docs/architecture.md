# Architecture sketch

Just enough structure to keep later milestones from forcing rewrites.
This sketch will change. Update it when a milestone changes it.

## Packages

```
NeoplexCore      (pure Swift, no AppKit; builds and tests on Linux)
  MsgPack        codec, including ext types
  RPC            request/response/notification, in both directions, over
                 stdio pipes or a Unix socket (M4b)
  Redraw         typed redraw events, decoded from msgpack
  Model          grids keyed by id, highlight table, cursor, modes, options
  Replay         read and write recorded sessions
  Input          KeyTranslator: key presses → nvim_input notation (M3)
  Nvim           login-shell env, finding nvim, the child process, and
                 NvimClient: spawn → client info → version check → ui_attach,
                 then redraw events batched up to each flush
  Servers        known-server list for the switcher: serverlist({info})
                 from the current server, SSH hosts, socket-dir scan (M4b,
                 Nvim/ServerDiscovery.swift)
                 NvimSession: one window's tie to nvim, replacing its
                 NvimClient on `restart` and `connect` (M4b)

NeoplexRender    (macOS)
  Renderer       protocol: draw a frozen Model snapshot
  FontSet        guifont + linespace → four faces (real or synthesized),
                 fallback cascade and cell metrics (M5)
  Shaper         cell runs → positioned glyph runs (CoreText, M5), cached;
                 the backend only draws the runs
  BoxDrawing     box, block and Powerline characters → cell-filling
                 rects and paths, instead of font glyphs (M5)
  Frame          FrameBuilder: snapshot → ordered draw ops (fills, glyph
                 runs, box characters, underline patterns), with each
                 row's ops cached by the row's storage (M7). Both backends
                 paint the same list
  CoreTextRenderer  reference backend (M2): paints a Frame with CoreGraphics
  MetalRenderer  GPU backend (M7): one instanced draw of quads per frame,
                 shaders compiled from source at startup
  GlyphAtlas     glyphs, box characters and underline pieces, rasterized
                 once with CoreGraphics at the display's scale (M7)
  SmoothingLevels  CoreGraphics' color-dependent font smoothing, probed
                 so atlas glyphs match CoreText's weight (M7)
  CursorAnimator cursor slides between cells and blink fades, as a
                 CursorDrawing each frame (M8); AnimationStyle lives here
  ChromePalette  window chrome colors from nvim's background, Glass or
                 Classic, tinted or not (M8)

Neoplex.app      (AppKit)
  Session        one NvimSession and one Model per window
  GridView       hosts a renderer backend (input, IME and mouse from M3);
                 for Metal, a CAMetalLayer subview driven by the view's
                 display link, and an overlay for IME marked text
  ChromeView     the window's content (M8): frame, card and header around
                 the GridView, traffic lights moved into the header
  App            menus, settings, documents
```

Keeping `NeoplexCore` free of AppKit is what makes replay tests cheap and
CI-friendly.

## Data flow

```
nvim stdout ─▶ [RPC read thread] ─▶ decode ─▶ events queued per batch
                                                      │ on flush
                                                      ▼
                                   [model queue] apply events → Model
                                                      │ freeze snapshot
                                                      ▼
                      [main / display link] Renderer draws the latest snapshot
input (keys, mouse, resize) ─▶ RPC write (serialized) ─▶ nvim stdin
```

- Apply events as they arrive, but **publish a snapshot only on `flush`**.
  The renderer never sees a half-applied batch.
- The renderer draws at most once per display refresh, always from the
  newest snapshot. Snapshots in between are dropped.
- Snapshots are cheap through copy-on-write rows, or a dirty-row list plus
  an immutable row store.

## Invariants

1. The grid decides positions and widths. Glyphs fit inside cells.
2. The model is multigrid-shaped from M2: `grids: [GridID: Grid]`.
3. Every request from nvim gets a response.
4. The GUI never blocks on nvim from the main thread. Use asynchronous
   requests with callbacks, or `async`.
5. One `Session` per window. Nothing global holds nvim state.
6. A `Session` outlives its connection. `:restart` and `:connect` swap
   the nvim connection (stdio to a child, or a Unix socket) inside the
   same `Session` and window. A closed channel is only an exit or a crash
   when no `restart` or `connect` event came first (roadmap M4b).
