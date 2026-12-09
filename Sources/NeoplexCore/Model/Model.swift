/// The UI state nvim has described so far: grids, highlights, cursor and
/// modes.
///
/// A value type, so a copy is a frozen snapshot. Apply a whole redraw batch
/// (ending with `flush`) before handing a copy to the renderer; it must
/// never see a half-applied batch.
public struct Model: Sendable, Equatable {
    public struct DefaultColors: Sendable, Equatable {
        public var foreground: RGBColor
        public var background: RGBColor
        public var special: RGBColor

        public init(foreground: RGBColor, background: RGBColor, special: RGBColor) {
            self.foreground = foreground
            self.background = background
            self.special = special
        }

        /// What nvim reports before any colorscheme on a dark background.
        public static let initial = DefaultColors(foreground: 0xFFFFFF, background: 0x000000, special: 0xFF0000)
    }

    public struct Cursor: Sendable, Equatable {
        public var grid: GridID
        public var row: Int
        public var col: Int

        public init(grid: GridID, row: Int, col: Int) {
            self.grid = grid
            self.row = row
            self.col = col
        }
    }

    /// Grids by id. Only grid 1 exists until multigrid (M9).
    public internal(set) var grids: [GridID: Grid] = [:]
    /// Highlight attributes by hl id. Id 0 is the defaults and is never defined.
    public internal(set) var highlights: [Int: HighlightAttributes] = [:]
    /// Highlight group names to hl ids, from `hl_group_set`.
    public internal(set) var highlightGroups: [String: Int] = [:]
    public internal(set) var defaultColors = DefaultColors.initial
    public internal(set) var cursor = Cursor(grid: 1, row: 0, col: 0)

    public internal(set) var cursorStyleEnabled = false
    public internal(set) var modeInfo: [ModeInfo] = []
    public internal(set) var mode = "normal"
    public internal(set) var modeIndex = 0
    /// UI options from `option_set` (`guifont`, `linespace`, …).
    public internal(set) var options: [String: MsgPackValue] = [:]
    public internal(set) var title = ""
    public internal(set) var busy = false

    /// How many `flush` events have been applied.
    public internal(set) var flushCount = 0

    public init() {}

    /// The attributes of an hl id, or the empty set for 0 and unknown ids.
    public func attributes(_ hlID: Int) -> HighlightAttributes {
        highlights[hlID] ?? HighlightAttributes()
    }

    public mutating func apply(_ events: [RedrawEvent]) {
        for event in events { apply(event) }
    }

    public mutating func apply(_ event: RedrawEvent) {
        switch event {
        case let .gridResize(id, width, height):
            if grids[id] == nil {
                grids[id] = Grid(id: id, width: width, height: height)
            } else {
                grids[id]!.resize(width: width, height: height)
            }
        case let .gridClear(id):
            grids[id]?.clear()
        case let .gridDestroy(id):
            grids[id] = nil
        case let .gridCursorGoto(id, row, col):
            cursor = Cursor(grid: id, row: row, col: col)
        case let .gridLine(id, row, colStart, cells, _):
            grids[id]?.setLine(row: row, colStart: colStart, cells: cells)
        case let .gridScroll(id, top, bottom, left, right, rows):
            grids[id]?.scroll(top: top, bottom: bottom, left: left, right: right, count: rows)

        case let .defaultColorsSet(fg, bg, sp):
            let initial = DefaultColors.initial
            defaultColors = DefaultColors(
                foreground: fg ?? initial.foreground,
                background: bg ?? initial.background,
                special: sp ?? initial.special)
        case let .hlAttrDefine(id, attributes):
            highlights[id] = attributes
        case let .hlGroupSet(name, id):
            highlightGroups[name] = id

        case let .modeInfoSet(enabled, modes):
            cursorStyleEnabled = enabled
            modeInfo = modes
        case let .modeChange(name, index):
            mode = name
            modeIndex = index
        case let .optionSet(name, value):
            options[name] = value
        case let .setTitle(text):
            title = text
        case .busyStart:
            busy = true
        case .busyStop:
            busy = false
        case .flush:
            flushCount += 1

        case .setIcon, .mouseOn, .mouseOff, .bell, .visualBell, .suspend, .updateMenu, .chdir,
             .restart, .connect, .unknown, .malformed:
            break
        }
    }
}
