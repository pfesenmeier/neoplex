/// A mouse event for `nvim_input_mouse`, described without AppKit.
///
/// nvim counts double, triple and quadruple clicks itself from the timing
/// and position of presses (honouring 'mousetime'), so a press never
/// carries a click count.
public struct MouseInput: Sendable, Equatable {
    public enum Button: String, Sendable {
        case left, right, middle, x1, x2, wheel, move
    }

    public enum Action: String, Sendable {
        case press, drag, release
        /// Wheel directions. "up" shows earlier lines.
        case up, down, left, right
        /// Sent with the "move" button, where nvim ignores the action.
        case move
    }

    public var button: Button
    public var action: Action
    public var modifiers: KeyPress.Modifiers
    public var row: Int
    public var col: Int

    public init(button: Button, action: Action, modifiers: KeyPress.Modifiers = [], row: Int, col: Int) {
        self.button = button
        self.action = action
        self.modifiers = modifiers
        self.row = row
        self.col = col
    }

    /// The modifier argument of `nvim_input_mouse`, one letter per key.
    public var modifierString: String {
        var s = ""
        if modifiers.contains(.control) { s += "C" }
        if !modifiers.isDisjoint(with: .option) { s += "A" }
        if modifiers.contains(.command) { s += "D" }
        if modifiers.contains(.shift) { s += "S" }
        return s
    }

    /// The grid cell under a point, with the origin at the grid's top left.
    /// Points outside the grid land on the nearest edge cell, so a drag
    /// past the edge keeps extending the selection.
    public static func cell(x: Double, y: Double, cellWidth: Double, cellHeight: Double,
                            columns: Int, rows: Int) -> (row: Int, col: Int) {
        let row = Int((y / cellHeight).rounded(.down))
        let col = Int((x / cellWidth).rounded(.down))
        return (min(max(row, 0), max(rows - 1, 0)), min(max(col, 0), max(columns - 1, 0)))
    }
}

/// The 'mousescroll' option: how many lines or columns one wheel event scrolls.
public struct MouseScroll: Sendable, Equatable {
    public var vertical: Int
    public var horizontal: Int

    public init(vertical: Int = 3, horizontal: Int = 6) {
        self.vertical = vertical
        self.horizontal = horizontal
    }

    /// Parses "ver:3,hor:6". Parts that are missing keep nvim's defaults.
    public init(parsing value: String) {
        self.init()
        for part in value.split(separator: ",") {
            let pair = part.split(separator: ":", maxSplits: 1)
            guard pair.count == 2, let n = Int(pair[1]), n >= 0 else { continue }
            switch pair[0] {
            case "ver": vertical = n
            case "hor": horizontal = n
            default: break
            }
        }
    }
}

/// Turns scroll deltas into whole wheel events.
///
/// Trackpad deltas are in points: one wheel event is sent for every
/// 'mousescroll' lines' worth of cell height the fingers move, so the text
/// keeps up with them. Mouse wheel deltas are in lines, and each whole line
/// is one wheel event, as in a terminal. Momentum events after a flick are
/// counted like any others.
///
/// A trackpad gesture is locked to the axis it starts on, so a slightly
/// diagonal swipe through a file with 'nowrap' doesn't drift sideways.
public struct ScrollAccumulator: Sendable {
    public enum Axis: Sendable { case vertical, horizontal }

    /// What a scroll event carried.
    public struct Delta: Sendable {
        /// Positive moves the content right and down (shows earlier columns
        /// and lines), as `NSEvent.scrollingDeltaX/Y` do.
        public var x: Double
        public var y: Double
        /// True for trackpads and other devices that report points.
        public var precise: Bool
        /// True on the first event of a new trackpad gesture.
        public var began: Bool

        public init(x: Double, y: Double, precise: Bool, began: Bool = false) {
            self.x = x
            self.y = y
            self.precise = precise
            self.began = began
        }
    }

    private var x = 0.0
    private var y = 0.0
    private var axis: Axis?

    public init() {}

    /// Adds a delta and returns the wheel events it completes, as
    /// direction and count.
    public mutating func add(_ delta: Delta, cellWidth: Double, cellHeight: Double,
                             scroll: MouseScroll) -> [(MouseInput.Action, Int)] {
        var dx = delta.x
        var dy = delta.y
        if delta.precise {
            if delta.began { reset() }
            if axis == nil, dx != 0 || dy != 0 { axis = abs(dy) >= abs(dx) ? .vertical : .horizontal }
            if axis == .vertical { dx = 0 } else { dy = 0 }
            // Points to lines, then lines to wheel events.
            dx /= cellWidth * Double(max(scroll.horizontal, 1))
            dy /= cellHeight * Double(max(scroll.vertical, 1))
        }
        // A change of direction drops what was left over from the old one.
        if dx != 0, (dx > 0) != (x > 0), x != 0 { x = 0 }
        if dy != 0, (dy > 0) != (y > 0), y != 0 { y = 0 }
        x += dx
        y += dy

        var out: [(MouseInput.Action, Int)] = []
        let rows = Int(y.rounded(.towardZero))
        if rows != 0 {
            y -= Double(rows)
            out.append((rows > 0 ? .up : .down, abs(rows)))
        }
        let cols = Int(x.rounded(.towardZero))
        if cols != 0 {
            x -= Double(cols)
            out.append((cols > 0 ? .left : .right, abs(cols)))
        }
        return out
    }

    /// Forgets partial lines and the axis lock.
    public mutating func reset() {
        x = 0
        y = 0
        axis = nil
    }
}

/// Where nvim's windows sit on the screen grid, for choosing the pointer
/// shape. Fetched from nvim with `lua`; not part of the redraw stream
/// until multigrid.
public struct ScreenLayout: Sendable, Equatable {
    public struct Window: Sendable, Equatable {
        /// Top row, including the winbar, and leftmost column, from 0.
        public var row: Int
        public var col: Int
        /// 1 when the window has a winbar.
        public var winbar: Int
        /// Text rows, not counting the winbar or statusline.
        public var height: Int
        public var width: Int
        public var floating: Bool

        public init(row: Int, col: Int, winbar: Int = 0, height: Int, width: Int, floating: Bool = false) {
            self.row = row
            self.col = col
            self.winbar = winbar
            self.height = height
            self.width = width
            self.floating = floating
        }

        /// The row just below the text: a statusline, separator or the command line.
        var bottom: Int { row + winbar + height }
        var right: Int { col + width }
    }

    /// What lies under the pointer.
    public enum Region: Sendable, Equatable {
        /// Buffer text in a window.
        case text
        /// A vertical separator, which drags sideways.
        case verticalSeparator
        /// A statusline or horizontal separator, which drags up and down.
        case horizontalSeparator
        /// The tabline, a winbar, the command line or anything else.
        case other
    }

    public var lines: Int
    public var columns: Int
    public var cmdheight: Int
    public var windows: [Window]
    public var mouseScroll: MouseScroll

    public init(lines: Int, columns: Int, cmdheight: Int, windows: [Window], mouseScroll: MouseScroll = MouseScroll()) {
        self.lines = lines
        self.columns = columns
        self.cmdheight = cmdheight
        self.windows = windows
        self.mouseScroll = mouseScroll
    }

    public func region(row: Int, col: Int) -> Region {
        for w in windows where w.floating {
            if (w.row ..< w.bottom).contains(row), (w.col ..< w.right).contains(col) { return .text }
        }
        // The row under a window is a statusline or separator unless it is
        // the command line ('laststatus' 0, or 1 with one window).
        let commandLine = lines - cmdheight
        for w in windows where !w.floating {
            let border = w.bottom < commandLine
            if (w.col ..< w.right).contains(col) {
                if row >= w.row, row < w.row + w.winbar { return .other }
                if (w.row + w.winbar ..< w.bottom).contains(row) { return .text }
                if row == w.bottom, border { return .horizontalSeparator }
            }
            // The separator runs down the window's right side, beside its statusline too.
            if col == w.right, w.right < columns, row >= w.row, row < w.bottom + (border ? 1 : 0) {
                return .verticalSeparator
            }
        }
        return .other
    }

    /// Lua that returns the layout of the current tabpage, for `init(_:)`.
    public static let lua = """
        local wins = {}
        for _, w in ipairs(vim.api.nvim_tabpage_list_wins(0)) do
          local i = vim.fn.getwininfo(w)[1]
          local c = vim.api.nvim_win_get_config(w)
          if i and not c.hide then
            wins[#wins + 1] = {i.winrow - 1, i.wincol - 1, i.winbar, i.height, i.width, c.relative ~= ''}
          end
        end
        return {vim.o.lines, vim.o.columns, vim.o.cmdheight, vim.o.mousescroll, wins}
        """

    /// Reads what `lua` returned.
    public init?(_ value: MsgPackValue) {
        guard let a = value.arrayValue, a.count == 5,
              let lines = a[0].intValue, let columns = a[1].intValue, let cmdheight = a[2].intValue,
              let scroll = a[3].stringValue, let wins = a[4].arrayValue
        else { return nil }
        var windows: [Window] = []
        for w in wins {
            guard let f = w.arrayValue, f.count == 6,
                  let row = f[0].intValue, let col = f[1].intValue, let winbar = f[2].intValue,
                  let height = f[3].intValue, let width = f[4].intValue
            else { return nil }
            windows.append(Window(row: row, col: col, winbar: winbar, height: height, width: width,
                                  floating: f[5].boolValue ?? false))
        }
        self.init(lines: lines, columns: columns, cmdheight: cmdheight, windows: windows,
                  mouseScroll: MouseScroll(parsing: scroll))
    }
}
