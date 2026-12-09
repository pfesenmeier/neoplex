/// How the cursor looks in the current mode, from `mode_info_set` and
/// `mode_change`, with nvim's defaults filled in.
public struct CursorStyle: Sendable, Equatable {
    public typealias Shape = ModeInfo.CursorShape

    /// Blink timings in milliseconds. nil means the cursor doesn't blink.
    public struct Blink: Sendable, Equatable {
        public var wait: Int
        public var on: Int
        public var off: Int

        public init(wait: Int, on: Int, off: Int) {
            self.wait = wait
            self.on = on
            self.off = off
        }
    }

    public var shape: Shape
    /// How much of the cell a vertical or horizontal cursor covers, 1–100.
    public var cellPercentage: Int
    /// The highlight the cursor is drawn with. 0 means reverse the cell.
    public var attrID: Int
    public var blink: Blink?

    public init(shape: Shape = .block, cellPercentage: Int = 100, attrID: Int = 0, blink: Blink? = nil) {
        self.shape = shape
        self.cellPercentage = cellPercentage
        self.attrID = attrID
        self.blink = blink
    }

    /// The style nvim uses when `guicursor` is empty or cursor styling is off.
    public static let block = CursorStyle()

    public init(_ info: ModeInfo) {
        shape = info.cursorShape ?? .block
        // nvim leaves `cell_percentage` out or at 0 when `guicursor` gives no
        // size; its TUI then uses 25% for a bar or underline.
        let percentage = info.cellPercentage ?? 0
        cellPercentage = percentage > 0 ? min(percentage, 100) : (shape == .block ? 100 : 25)
        attrID = info.attrID ?? 0
        // A zero in any of the three turns blinking off (`:h guicursor`).
        if let wait = info.blinkWait, let on = info.blinkOn, let off = info.blinkOff,
           wait > 0, on > 0, off > 0 {
            blink = Blink(wait: wait, on: on, off: off)
        } else {
            blink = nil
        }
    }
}

extension Model {
    /// The cursor style for the current mode.
    public var cursorStyle: CursorStyle {
        guard cursorStyleEnabled, modeInfo.indices.contains(modeIndex) else { return .block }
        return CursorStyle(modeInfo[modeIndex])
    }
}
