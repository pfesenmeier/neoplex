public typealias GridID = Int

/// One cell entry from `grid_line`: text, an optional highlight id, and a
/// repeat count. A missing hl id means "same as the previous cell".
public struct GridLineCell: Sendable, Equatable {
    public var text: String
    public var hlID: Int?
    public var repeatCount: Int

    public init(text: String, hlID: Int? = nil, repeatCount: Int = 1) {
        self.text = text
        self.hlID = hlID
        self.repeatCount = repeatCount
    }
}

/// An RGB color as nvim sends it: 0xRRGGBB.
public typealias RGBColor = UInt32

/// The `rgb_attr` map of `hl_attr_define`. Missing colors mean "use the default".
public struct HighlightAttributes: Sendable, Equatable {
    public enum Underline: String, Sendable {
        case underline, undercurl, underdouble, underdotted, underdashed
    }

    public var foreground: RGBColor?
    public var background: RGBColor?
    public var special: RGBColor?
    public var reverse = false
    public var italic = false
    public var bold = false
    public var strikethrough = false
    public var underline: Underline?
    public var blend: Int?
    public var url: String?

    public init() {}

    init(_ map: MsgPackValue) {
        func color(_ key: String) -> RGBColor? { map[key]?.int64Value.map { RGBColor(truncatingIfNeeded: $0) } }
        foreground = color("foreground")
        background = color("background")
        special = color("special")
        reverse = map["reverse"]?.boolValue ?? false
        italic = map["italic"]?.boolValue ?? false
        bold = map["bold"]?.boolValue ?? false
        strikethrough = map["strikethrough"]?.boolValue ?? false
        // nvim sends at most one underline style.
        underline = [Underline.underline, .undercurl, .underdouble, .underdotted, .underdashed]
            .first { map[$0.rawValue]?.boolValue == true }
        blend = map["blend"]?.intValue
        url = map["url"]?.stringValue
    }
}

/// One entry of `mode_info_set`. Fields nvim leaves out stay nil.
public struct ModeInfo: Sendable, Equatable {
    public enum CursorShape: String, Sendable { case block, horizontal, vertical }

    public var name: String?
    public var shortName: String?
    public var cursorShape: CursorShape?
    public var cellPercentage: Int?
    public var blinkWait: Int?
    public var blinkOn: Int?
    public var blinkOff: Int?
    public var attrID: Int?
    public var mouseShape: Int?

    public init() {}

    init(_ map: MsgPackValue) {
        name = map["name"]?.stringValue
        shortName = map["short_name"]?.stringValue
        cursorShape = map["cursor_shape"]?.stringValue.flatMap(CursorShape.init(rawValue:))
        cellPercentage = map["cell_percentage"]?.intValue
        blinkWait = map["blinkwait"]?.intValue
        blinkOn = map["blinkon"]?.intValue
        blinkOff = map["blinkoff"]?.intValue
        attrID = map["attr_id"]?.intValue
        mouseShape = map["mouse_shape"]?.intValue
    }
}

/// A typed event from a `redraw` notification. See nvim's `:h ui-events`.
///
/// Events the GUI doesn't handle yet decode as `.unknown`, so a newer nvim
/// never breaks decoding. Events whose arguments don't match the expected
/// shape decode as `.malformed`.
public enum RedrawEvent: Sendable, Equatable {
    // Global
    case modeInfoSet(cursorStyleEnabled: Bool, modes: [ModeInfo])
    case modeChange(mode: String, index: Int)
    case optionSet(name: String, value: MsgPackValue)
    case setTitle(String)
    case setIcon(String)
    case mouseOn
    case mouseOff
    case busyStart
    case busyStop
    case bell
    case visualBell
    case suspend
    case updateMenu
    case chdir(String)
    case flush

    // UI lifecycle (0.12+). These ask the UI to attach somewhere else and
    // are not followed by a flush.
    /// `:restart`: the old server is about to exit. `chanConfig` is the
    /// channel's properties to restore with `nvim_chan_set` (0.13; an empty
    /// map before that).
    case restart(address: String, chanConfig: MsgPackValue)
    /// `:connect`: nvim detached this UI and wants it attached to `address`.
    case connect(address: String)

    // Highlights
    /// A nil color is one nvim sent as -1: no color set, use the built-in default.
    case defaultColorsSet(foreground: RGBColor?, background: RGBColor?, special: RGBColor?)
    case hlAttrDefine(id: Int, attributes: HighlightAttributes)
    case hlGroupSet(name: String, id: Int)

    // Grid (ext_linegrid)
    case gridResize(grid: GridID, width: Int, height: Int)
    case gridClear(grid: GridID)
    case gridDestroy(grid: GridID)
    case gridCursorGoto(grid: GridID, row: Int, col: Int)
    case gridLine(grid: GridID, row: Int, colStart: Int, cells: [GridLineCell], wrap: Bool)
    case gridScroll(grid: GridID, top: Int, bottom: Int, left: Int, right: Int, rows: Int)

    case unknown(name: String, args: [MsgPackValue])
    case malformed(name: String, args: [MsgPackValue])

    public var name: String {
        switch self {
        case .modeInfoSet: return "mode_info_set"
        case .modeChange: return "mode_change"
        case .optionSet: return "option_set"
        case .setTitle: return "set_title"
        case .setIcon: return "set_icon"
        case .mouseOn: return "mouse_on"
        case .mouseOff: return "mouse_off"
        case .busyStart: return "busy_start"
        case .busyStop: return "busy_stop"
        case .bell: return "bell"
        case .visualBell: return "visual_bell"
        case .suspend: return "suspend"
        case .updateMenu: return "update_menu"
        case .chdir: return "chdir"
        case .flush: return "flush"
        case .restart: return "restart"
        case .connect: return "connect"
        case .defaultColorsSet: return "default_colors_set"
        case .hlAttrDefine: return "hl_attr_define"
        case .hlGroupSet: return "hl_group_set"
        case .gridResize: return "grid_resize"
        case .gridClear: return "grid_clear"
        case .gridDestroy: return "grid_destroy"
        case .gridCursorGoto: return "grid_cursor_goto"
        case .gridLine: return "grid_line"
        case .gridScroll: return "grid_scroll"
        case let .unknown(name, _), let .malformed(name, _): return name
        }
    }
}

extension RedrawEvent {
    /// Decodes the params of a `redraw` notification.
    ///
    /// The params are a list of batches, `[name, args1, args2, ...]`, where
    /// each `args` is one call of that event.
    public static func decode(redrawParams params: [MsgPackValue]) -> [RedrawEvent] {
        var events: [RedrawEvent] = []
        events.reserveCapacity(params.count)
        for batch in params {
            guard let items = batch.arrayValue, let name = items.first?.stringValue else { continue }
            for call in items.dropFirst() {
                events.append(decode(name: name, args: call.arrayValue ?? []))
            }
        }
        return events
    }

    /// Decodes one call of one event.
    public static func decode(name: String, args a: [MsgPackValue]) -> RedrawEvent {
        func int(_ i: Int) -> Int? { a.indices.contains(i) ? a[i].intValue : nil }
        func str(_ i: Int) -> String? { a.indices.contains(i) ? a[i].stringValue : nil }
        let bad = RedrawEvent.malformed(name: name, args: a)

        switch name {
        case "mode_info_set":
            guard let enabled = a.first?.boolValue, let modes = a[safe: 1]?.arrayValue else { return bad }
            return .modeInfoSet(cursorStyleEnabled: enabled, modes: modes.map(ModeInfo.init))
        case "mode_change":
            guard let mode = str(0), let index = int(1) else { return bad }
            return .modeChange(mode: mode, index: index)
        case "option_set":
            guard let name = str(0), let value = a[safe: 1] else { return bad }
            return .optionSet(name: name, value: value)
        case "set_title":
            guard let title = str(0) else { return bad }
            return .setTitle(title)
        case "set_icon":
            guard let icon = str(0) else { return bad }
            return .setIcon(icon)
        case "chdir":
            guard let path = str(0) else { return bad }
            return .chdir(path)
        case "mouse_on": return .mouseOn
        case "mouse_off": return .mouseOff
        case "busy_start": return .busyStart
        case "busy_stop": return .busyStop
        case "bell": return .bell
        case "visual_bell": return .visualBell
        case "suspend": return .suspend
        case "update_menu": return .updateMenu
        case "flush": return .flush
        case "restart":
            guard let address = str(0) else { return bad }
            return .restart(address: address, chanConfig: a[safe: 1] ?? .map([]))
        case "connect":
            guard let address = str(0) else { return bad }
            return .connect(address: address)

        case "default_colors_set":
            guard let fg = a[safe: 0]?.int64Value, let bg = a[safe: 1]?.int64Value, let sp = a[safe: 2]?.int64Value
            else { return bad }
            // nvim sends -1 for a color that is not set, e.g. after `:hi clear Normal`.
            func color(_ value: Int64) -> RGBColor? { value < 0 ? nil : RGBColor(truncatingIfNeeded: value) }
            return .defaultColorsSet(foreground: color(fg), background: color(bg), special: color(sp))
        case "hl_attr_define":
            guard let id = int(0), let rgb = a[safe: 1], rgb.mapValue != nil else { return bad }
            return .hlAttrDefine(id: id, attributes: HighlightAttributes(rgb))
        case "hl_group_set":
            guard let name = str(0), let id = int(1) else { return bad }
            return .hlGroupSet(name: name, id: id)

        case "grid_resize":
            guard let grid = int(0), let width = int(1), let height = int(2) else { return bad }
            return .gridResize(grid: grid, width: width, height: height)
        case "grid_clear":
            guard let grid = int(0) else { return bad }
            return .gridClear(grid: grid)
        case "grid_destroy":
            guard let grid = int(0) else { return bad }
            return .gridDestroy(grid: grid)
        case "grid_cursor_goto":
            guard let grid = int(0), let row = int(1), let col = int(2) else { return bad }
            return .gridCursorGoto(grid: grid, row: row, col: col)
        case "grid_scroll":
            guard let grid = int(0), let top = int(1), let bottom = int(2), let left = int(3),
                  let right = int(4), let rows = int(5)
            else { return bad }
            return .gridScroll(grid: grid, top: top, bottom: bottom, left: left, right: right, rows: rows)
        case "grid_line":
            guard let grid = int(0), let row = int(1), let col = int(2), let rawCells = a[safe: 3]?.arrayValue
            else { return bad }
            var cells: [GridLineCell] = []
            cells.reserveCapacity(rawCells.count)
            for raw in rawCells {
                guard let parts = raw.arrayValue, let text = parts.first?.stringValue else { return bad }
                let hlID = parts[safe: 1]?.intValue
                let repeatCount = parts[safe: 2]?.intValue ?? 1
                cells.append(GridLineCell(text: text, hlID: hlID, repeatCount: repeatCount))
            }
            // The wrap flag was added in nvim 0.10.
            let wrap = a[safe: 4]?.boolValue ?? false
            return .gridLine(grid: grid, row: row, colStart: col, cells: cells, wrap: wrap)

        default:
            return .unknown(name: name, args: a)
        }
    }
}

extension Array {
    subscript(safe index: Int) -> Element? { indices.contains(index) ? self[index] : nil }
}
