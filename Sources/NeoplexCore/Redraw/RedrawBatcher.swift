/// Collects redraw events across notifications and hands them out one
/// complete batch at a time, ending at `flush`.
///
/// nvim may split one screen update over several `redraw` notifications.
/// Only at `flush` is the state consistent enough to show.
public struct RedrawBatcher {
    private var pending: [RedrawEvent] = []

    public init() {}

    /// Events received since the last flush.
    public var pendingCount: Int { pending.count }

    /// Adds the events of one `redraw` notification. Returns every batch that
    /// this completed, each ending with its `.flush` event.
    public mutating func add(_ events: [RedrawEvent]) -> [[RedrawEvent]] {
        var batches: [[RedrawEvent]] = []
        for event in events {
            pending.append(event)
            if case .flush = event {
                batches.append(pending)
                pending.removeAll(keepingCapacity: true)
            }
        }
        return batches
    }
}

extension RedrawEvent {
    /// A one-line description that keeps long events short, for logs.
    public var summary: String {
        switch self {
        case let .gridLine(grid, row, col, cells, wrap):
            let text = cells.map { String(repeating: $0.text, count: max(0, min($0.repeatCount, 200))) }.joined()
            let shown = text.count > 60 ? String(text.prefix(60)) + "…" : text
            return "grid_line grid=\(grid) row=\(row) col=\(col) \(String(reflecting: shown))\(wrap ? " wrap" : "")"
        case let .hlAttrDefine(id, attrs):
            var parts = ["id=\(id)"]
            if let fg = attrs.foreground { parts.append("fg=#" + hex(fg)) }
            if let bg = attrs.background { parts.append("bg=#" + hex(bg)) }
            if let sp = attrs.special { parts.append("sp=#" + hex(sp)) }
            if attrs.bold { parts.append("bold") }
            if attrs.italic { parts.append("italic") }
            if attrs.reverse { parts.append("reverse") }
            if attrs.strikethrough { parts.append("strikethrough") }
            if let u = attrs.underline { parts.append(u.rawValue) }
            return "hl_attr_define " + parts.joined(separator: " ")
        case let .defaultColorsSet(fg, bg, sp):
            func show(_ c: RGBColor?) -> String { c.map { "#" + hex($0) } ?? "unset" }
            return "default_colors_set fg=\(show(fg)) bg=\(show(bg)) sp=\(show(sp))"
        case let .modeInfoSet(enabled, modes):
            return "mode_info_set enabled=\(enabled) modes=\(modes.compactMap(\.shortName).joined(separator: ","))"
        case let .modeChange(mode, index): return "mode_change \(mode) \(index)"
        case let .restart(address, config): return "restart \(address) \(config)"
        case let .connect(address): return "connect \(address)"
        case let .optionSet(name, value): return "option_set \(name)=\(value)"
        case let .setTitle(t): return "set_title \(String(reflecting: t))"
        case let .setIcon(t): return "set_icon \(String(reflecting: t))"
        case let .chdir(p): return "chdir \(p)"
        case let .hlGroupSet(name, id): return "hl_group_set \(name)=\(id)"
        case let .gridResize(g, w, h): return "grid_resize grid=\(g) \(w)x\(h)"
        case let .gridClear(g): return "grid_clear grid=\(g)"
        case let .gridDestroy(g): return "grid_destroy grid=\(g)"
        case let .gridCursorGoto(g, r, c): return "grid_cursor_goto grid=\(g) row=\(r) col=\(c)"
        case let .gridScroll(g, t, b, l, r, rows):
            return "grid_scroll grid=\(g) top=\(t) bot=\(b) left=\(l) right=\(r) rows=\(rows)"
        case let .unknown(name, args): return "\(name) (unhandled, \(args.count) args)"
        case let .malformed(name, args): return "\(name) (MALFORMED: \(args))"
        default: return name
        }
    }
}

func hex(_ color: RGBColor) -> String {
    let s = String(color, radix: 16)
    return String(repeating: "0", count: max(0, 6 - s.count)) + s
}
