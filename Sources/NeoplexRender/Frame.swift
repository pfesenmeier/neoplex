import CoreGraphics
import NeoplexCore

/// One frame as a list of drawing operations, in the order they are drawn.
///
/// Both backends paint the same list, so the choices about what goes where
/// (colors, the cursor, runs, lines) are made once, here. Coordinates are
/// in points with the origin at the bottom-left and y going up, as in a
/// CGContext.
public struct Frame {
    public enum Op {
        /// A solid rectangle.
        case fill(CGRect, RGBColor)
        /// A shaped run, with `origin` the start of its first cell on the baseline.
        case glyphs(GlyphRun, origin: CGPoint, color: RGBColor)
        /// A box-drawing, block or Powerline character filling `cell`.
        case box(String, cell: CGRect, color: RGBColor)
        /// A dotted, dashed or curly underline from `x0` to `x1`.
        case pattern(Pattern, color: RGBColor)
        /// Another op drawn at `alpha` opacity, for a cursor that fades or moves.
        indirect case faded(Op, alpha: CGFloat)
    }

    /// An underline that isn't a plain rectangle.
    public struct Pattern: Hashable {
        public enum Style: Hashable { case dotted, dashed, curl }
        public var style: Style
        public var x0: CGFloat
        public var x1: CGFloat
        /// The line's center.
        public var y: CGFloat
        /// The bottom of the cell, which a curl stays above.
        public var bottom: CGFloat
        public var thickness: CGFloat
        /// The length of one wave of a curl: a cell's width.
        public var period: CGFloat
    }

    /// The area drawn, filled with `background` before any op.
    public var size: CGSize
    public var background: RGBColor
    /// How opaque `background` is. Below 1 when the window is translucent;
    /// cells with a color of their own stay opaque.
    public var backgroundAlpha: CGFloat = 1
    public var ops: [Op] = []
}

/// How the cursor is drawn in one frame. The view sets it to move the
/// cursor smoothly between cells and to fade it in and out as it blinks.
public struct CursorDrawing: Equatable, Sendable {
    /// 0 hides the cursor, 1 draws it in full.
    public var opacity: CGFloat
    /// Where its top-left is drawn, in cells from the grid's top-left, and
    /// fractional while it moves. Nil draws it at nvim's cursor.
    public var position: CGPoint?

    public init(opacity: CGFloat = 1, position: CGPoint? = nil) {
        self.opacity = opacity
        self.position = position
    }

    public static let visible = CursorDrawing()
    public static let hidden = CursorDrawing(opacity: 0)

    /// True when the cursor is drawn as nvim would: in full, in its cell.
    var isResting: Bool { opacity >= 1 && position == nil }
}

/// Turns a model snapshot into a `Frame`.
///
/// Each row's ops are kept from frame to frame. A row nvim didn't touch
/// keeps its storage in the model (rows are copy-on-write arrays, and a
/// full-width scroll moves them whole), so a row is found again by the
/// address of its storage. The cache holds the row itself, so that address
/// can't be reused by another row while the entry exists.
///
/// Not thread-safe: each renderer has its own.
final class FrameBuilder {
    let fonts: FontSet
    let shaper: Shaper
    var cellSize: CGSize { fonts.cellSize }

    private struct RowKey: Hashable {
        let storage: UInt
        /// The columns a block cursor covers on this row, which draw in its colors.
        let cursor: Range<Int>
    }
    /// A row's ops, with y relative to the row's top.
    private struct RowOps {
        let row: [Cell]
        let backgrounds: [Frame.Op]
        let text: [Frame.Op]
    }
    private var rows: [RowKey: RowOps] = [:]
    /// What the cached ops were drawn with; a change empties the cache.
    private var cachedHighlights: [Int: HighlightAttributes] = [:]
    private var cachedDefaults = Model.DefaultColors.initial
    private var cachedCursorAttrID = 0
    private static let rowLimit = 4096

    init(fonts: FontSet, shaper: Shaper) {
        self.fonts = fonts
        self.shaper = shaper
    }

    func frame(_ snapshot: Model, size: CGSize, cursor drawing: CursorDrawing, backgroundAlpha: CGFloat = 1) -> Frame {
        var frame = Frame(size: size, background: snapshot.defaultColors.background)
        frame.backgroundAlpha = backgroundAlpha
        guard let grid = snapshot.grids[1] else { return frame }
        frame.ops.reserveCapacity(grid.height * 8)
        let style = snapshot.cursorStyle
        if snapshot.highlights != cachedHighlights || snapshot.defaultColors != cachedDefaults || style.attrID != cachedCursorAttrID
            || rows.count > Self.rowLimit {
            rows.removeAll(keepingCapacity: true)
            cachedHighlights = snapshot.highlights
            cachedDefaults = snapshot.defaultColors
            cachedCursorAttrID = style.attrID
        }
        var palette = Palette(model: snapshot, cursorAttrID: style.attrID)
        // A cursor highlight with blend=100 hides the cursor, as in nvim's TUI.
        // Plugins use it to hide the cursor while a picker or popup is open.
        let blendedAway = style.attrID != 0 && snapshot.highlights[style.attrID]?.blend == 100
        let showCursor = drawing.opacity > 0 && !snapshot.busy && !blendedAway
        let cursor = showCursor ? cursorColumns(snapshot, grid) : (row: -1, cols: 0 ..< 0)
        // A block cursor recolors whole cells; a bar or underline is drawn on
        // top. A cursor that is moving or fading is drawn on top too, as a
        // translucent overlay, so the rows under it stay cached.
        let blockCols = style.shape == .block && drawing.isResting ? cursor.cols : 0 ..< 0

        var rowOps: [RowOps] = []
        rowOps.reserveCapacity(grid.height)
        var seen = Set<RowKey>()
        for r in 0 ..< grid.height {
            let row = grid.rows[r]
            let cursorCols = cursor.row == r ? blockCols : 0 ..< 0
            let key = RowKey(storage: row.withUnsafeBufferPointer { UInt(bitPattern: $0.baseAddress) }, cursor: cursorCols)
            seen.insert(key)
            if let hit = rows[key], hit.row.count == row.count {
                rowOps.append(hit)
                continue
            }
            var backgrounds = Frame(size: size, background: frame.background)
            var text = Frame(size: size, background: frame.background)
            addBackgrounds(row, cursorCols: cursorCols, top: 0, palette: &palette, to: &backgrounds)
            addText(row, cursorCols: cursorCols, top: 0, palette: &palette, to: &text)
            let ops = RowOps(row: row, backgrounds: backgrounds.ops, text: text.ops)
            rows[key] = ops
            rowOps.append(ops)
        }
        // Rows no longer on screen go, so the cache doesn't keep the storage
        // of every row ever drawn.
        if rows.count > 2 * grid.height { rows = rows.filter { seen.contains($0.key) } }

        // Every background before any text, so a colored row below doesn't
        // cut off the descenders of the row above.
        for (r, ops) in rowOps.enumerated() {
            let top = size.height - CGFloat(r) * cellSize.height
            for op in ops.backgrounds { frame.ops.append(op.moved(by: top)) }
        }
        for (r, ops) in rowOps.enumerated() {
            let top = size.height - CGFloat(r) * cellSize.height
            for op in ops.text { frame.ops.append(op.moved(by: top)) }
        }
        if !cursor.cols.isEmpty, style.shape != .block || !drawing.isResting {
            let hlID = grid[cursor.row, cursor.cols.lowerBound].hlID
            let colors = palette.colors(hlID, cursor: true)
            var overlay = Frame(size: size, background: frame.background)
            if let position = drawing.position {
                // Moving: the cursor's shape at a point between cells. The text
                // under it isn't redrawn, since it belongs to neither cell.
                // Whole points, so its edges stay crisp in both backends.
                let x = (position.x * cellSize.width).rounded()
                let top = (size.height - position.y * cellSize.height).rounded()
                let cols = 0 ..< cursor.cols.count
                if style.shape == .block {
                    overlay.ops.append(.fill(cellRect(cols, top: top).offsetBy(dx: x, dy: 0), colors.background))
                } else {
                    addBarCursor(style, cols: cols, top: top, color: colors.background, to: &overlay)
                    overlay.ops = overlay.ops.map { $0.moved(dx: x) }
                }
            } else {
                let top = size.height - CGFloat(cursor.row) * cellSize.height
                if style.shape == .block {
                    // Fading in place: the block, then the text under it in the
                    // cursor's colors, both at the cursor's opacity.
                    overlay.ops.append(.fill(cellRect(cursor.cols, top: top), colors.background))
                    let attributes = palette.attributes(hlID)
                    addGlyphs(grid.rows[cursor.row], cursor.cols, attributes: attributes, color: colors.foreground, top: top, to: &overlay)
                } else {
                    addBarCursor(style, cols: cursor.cols, top: top, color: colors.background, to: &overlay)
                }
            }
            let alpha = min(1, drawing.opacity)
            frame.ops += alpha < 1 ? overlay.ops.map { .faded($0, alpha: alpha) } : overlay.ops
        }
        return frame
    }

    /// A vertical bar at the left of the cell, or a horizontal bar along its
    /// bottom (across both halves of a wide character).
    private func addBarCursor(_ style: CursorStyle, cols: Range<Int>, top: CGFloat, color: RGBColor, to frame: inout Frame) {
        let fraction = CGFloat(style.cellPercentage) / 100
        let rect = cellRect(cols, top: top)
        if style.shape == .vertical {
            frame.ops.append(.fill(CGRect(x: rect.minX, y: rect.minY, width: max(1, (cellSize.width * fraction).rounded()), height: rect.height), color))
        } else {
            frame.ops.append(.fill(CGRect(x: rect.minX, y: rect.minY, width: rect.width, height: max(1, (cellSize.height * fraction).rounded())), color))
        }
    }

    /// The cursor's row and the columns it covers (two for a wide character).
    private func cursorColumns(_ model: Model, _ grid: Grid) -> (row: Int, cols: Range<Int>) {
        let c = model.cursor
        guard c.grid == grid.id, c.row >= 0, c.row < grid.height, c.col >= 0, c.col < grid.width else {
            return (-1, 0 ..< 0)
        }
        let wide = c.col + 1 < grid.width && grid[c.row, c.col + 1].text.isEmpty
        return (c.row, c.col ..< c.col + (wide ? 2 : 1))
    }

    private func addBackgrounds(_ row: [Cell], cursorCols: Range<Int>, top: CGFloat, palette: inout Palette, to frame: inout Frame) {
        let defaultBackground = palette.defaults.background
        var col = 0
        while col < row.count {
            let bg = palette.colors(row[col].hlID, cursor: cursorCols.contains(col)).background
            var end = col + 1
            while end < row.count, palette.colors(row[end].hlID, cursor: cursorCols.contains(end)).background == bg {
                end += 1
            }
            if bg != defaultBackground {
                frame.ops.append(.fill(cellRect(col ..< end, top: top), bg))
            }
            col = end
        }
    }

    /// Glyphs and lines for runs of cells that share an hl id. A run also
    /// breaks at a block cursor, which draws in its own colors.
    private func addText(_ row: [Cell], cursorCols: Range<Int>, top: CGFloat, palette: inout Palette, to frame: inout Frame) {
        var col = 0
        while col < row.count {
            let hlID = row[col].hlID
            let inCursor = cursorCols.contains(col)
            var end = col + 1
            while end < row.count, row[end].hlID == hlID, cursorCols.contains(end) == inCursor { end += 1 }

            let attributes = palette.attributes(hlID)
            let colors = palette.colors(hlID, cursor: inCursor)
            addGlyphs(row, col ..< end, attributes: attributes, color: colors.foreground, top: top, to: &frame)
            addLines(col ..< end, attributes: attributes, colors: colors, top: top, to: &frame)
            col = end
        }
    }

    private func addGlyphs(_ row: [Cell], _ cols: Range<Int>, attributes: HighlightAttributes, color: RGBColor,
                           top: CGFloat, to frame: inout Frame) {
        // Take in the second half of a wide character that ends the run, so the
        // shaper knows the glyph has two cells.
        var end = cols.upperBound
        while end < row.count, row[end].text.isEmpty { end += 1 }
        // Box-drawing and block characters are drawn as shapes, so the font
        // sees blanks in their place.
        var texts: [String] = []
        texts.reserveCapacity(end - cols.lowerBound)
        var hasText = false
        for col in cols.lowerBound ..< end {
            let text = row[col].text
            if BoxDrawing.handles(text) {
                let cell = CGRect(x: CGFloat(col) * cellSize.width, y: top - cellSize.height, width: cellSize.width, height: cellSize.height)
                frame.ops.append(.box(text, cell: cell, color: color))
                texts.append(" ")
            } else {
                if text != " ", !text.isEmpty { hasText = true }
                texts.append(text)
            }
        }
        guard hasText else { return }
        let origin = CGPoint(x: CGFloat(cols.lowerBound) * cellSize.width, y: top - fonts.baseline)
        for run in shaper.shape(texts, bold: attributes.bold, italic: attributes.italic) {
            frame.ops.append(.glyphs(run, origin: origin, color: color))
        }
    }

    private func addLines(_ cols: Range<Int>, attributes: HighlightAttributes, colors: ResolvedColors,
                          top: CGFloat, to frame: inout Frame) {
        guard attributes.underline != nil || attributes.strikethrough else { return }
        let x0 = CGFloat(cols.lowerBound) * cellSize.width
        let x1 = CGFloat(cols.upperBound) * cellSize.width
        let baselineY = top - fonts.baseline
        let t = fonts.lineThickness

        if attributes.strikethrough {
            // Whole-point origins put solid lines on pixel rows, so they draw crisp.
            frame.ops.append(.fill(CGRect(x: x0, y: (baselineY + fonts.strikePosition - t / 2).rounded(), width: x1 - x0, height: t),
                                   colors.foreground))
        }
        guard let style = attributes.underline else { return }

        // Keep the line inside the cell, even with fonts that put it very low.
        // A double underline needs room for its second line below the first.
        let bottom = top - cellSize.height
        let y = max(baselineY + fonts.underlinePosition, bottom + t * (style == .underdouble ? 3 : 2))
        let color = colors.special
        switch style {
        case .underline:
            frame.ops.append(.fill(CGRect(x: x0, y: (y - t / 2).rounded(), width: x1 - x0, height: t), color))
        case .underdouble:
            frame.ops.append(.fill(CGRect(x: x0, y: (y - t / 2).rounded(), width: x1 - x0, height: t), color))
            frame.ops.append(.fill(CGRect(x: x0, y: (y - t / 2).rounded() - 2 * t, width: x1 - x0, height: t), color))
        case .underdotted:
            frame.ops.append(.pattern(.init(style: .dotted, x0: x0, x1: x1, y: y, bottom: bottom, thickness: t, period: cellSize.width), color: color))
        case .underdashed:
            frame.ops.append(.pattern(.init(style: .dashed, x0: x0, x1: x1, y: y, bottom: bottom, thickness: t, period: cellSize.width), color: color))
        case .undercurl:
            frame.ops.append(.pattern(.init(style: .curl, x0: x0, x1: x1, y: y, bottom: bottom, thickness: t, period: cellSize.width), color: color))
        }
    }

    private func cellRect(_ cols: Range<Int>, top: CGFloat) -> CGRect {
        CGRect(
            x: CGFloat(cols.lowerBound) * cellSize.width,
            y: top - cellSize.height,
            width: CGFloat(cols.count) * cellSize.width,
            height: cellSize.height)
    }
}

/// Per-frame cache of resolved colors, so each hl id is resolved once.
private struct Palette {
    let defaults: Model.DefaultColors
    private let highlights: [Int: HighlightAttributes]
    /// The cursor's highlight; 0 reverses the cell under it.
    private let cursorAttrID: Int
    private var cache: [Int: ResolvedColors] = [:]

    init(model: Model, cursorAttrID: Int) {
        defaults = model.defaultColors
        highlights = model.highlights
        self.cursorAttrID = cursorAttrID
    }

    func attributes(_ id: Int) -> HighlightAttributes { highlights[id] ?? HighlightAttributes() }

    /// The colors of a cell with hl id `id`, or of the cursor over it.
    mutating func colors(_ id: Int, cursor: Bool) -> ResolvedColors {
        // Cursor entries use negative keys; real hl ids are never negative.
        let key = cursor ? -1 - id : id
        if let hit = cache[key] { return hit }
        var resolved = ResolvedColors(attributes(id), defaults: defaults, reversed: cursor)
        let attrs = attributes(cursorAttrID)
        // The cursor highlight's colors, falling back to the reversed cell for
        // any it leaves unset. A cursor highlight with `reverse` is ignored and
        // the cell is just reversed, as nvim's TUI does.
        if cursor, cursorAttrID != 0, !attrs.reverse {
            resolved.foreground = attrs.foreground ?? resolved.foreground
            resolved.background = attrs.background ?? resolved.background
        }
        cache[key] = resolved
        return resolved
    }
}

extension Frame.Op {
    /// The op moved up by `dy` points.
    func moved(by dy: CGFloat) -> Frame.Op { moved(dx: 0, dy: dy) }

    /// The op moved right by `dx` and up by `dy` points.
    func moved(dx: CGFloat, dy: CGFloat = 0) -> Frame.Op {
        switch self {
        case let .fill(rect, color):
            return .fill(rect.offsetBy(dx: dx, dy: dy), color)
        case let .glyphs(run, origin, color):
            return .glyphs(run, origin: CGPoint(x: origin.x + dx, y: origin.y + dy), color: color)
        case let .box(text, cell, color):
            return .box(text, cell: cell.offsetBy(dx: dx, dy: dy), color: color)
        case let .pattern(pattern, color):
            var p = pattern
            p.x0 += dx
            p.x1 += dx
            p.y += dy
            p.bottom += dy
            return .pattern(p, color: color)
        case let .faded(op, alpha):
            return .faded(op.moved(dx: dx, dy: dy), alpha: alpha)
        }
    }
}

extension Frame.Pattern {
    /// Strokes the pattern into `context`, in the same coordinates it was built in.
    func stroke(in context: CGContext) {
        let t = thickness
        context.setLineWidth(t)
        switch style {
        case .dotted, .dashed:
            context.setLineDash(phase: 0, lengths: style == .dotted ? [t, t] : [3 * t, 2 * t])
            context.move(to: CGPoint(x: x0, y: y))
            context.addLine(to: CGPoint(x: x1, y: y))
            context.strokePath()
        case .curl:
            // A wave with one period per cell, between the underline and the cell bottom.
            let amplitude = max(t, min(2 * t, (y - bottom) / 2))
            let mid = y - amplitude / 2
            context.move(to: CGPoint(x: x0, y: mid))
            var x = x0
            while x < x1 {
                let half = min(period / 2, x1 - x)
                context.addQuadCurve(to: CGPoint(x: x + half, y: mid), control: CGPoint(x: x + half / 2, y: mid + amplitude))
                let next = x + half
                let half2 = min(period / 2, x1 - next)
                if half2 > 0 {
                    context.addQuadCurve(to: CGPoint(x: next + half2, y: mid), control: CGPoint(x: next + half2 / 2, y: mid - amplitude))
                }
                x = next + half2
            }
            context.strokePath()
        }
    }
}
