import CoreGraphics
import CoreText
import Foundation
import NeoplexCore

/// Draws the grid with plain CoreText, one row at a time.
///
/// Correct before fast: every frame redraws the whole grid. Text goes
/// through the `Shaper`, which places each glyph in the cell it belongs to,
/// so a font's own advances never move a column.
public final class CoreTextRenderer: Renderer {
    public let fonts: FontSet
    public let shaper: Shaper
    public var cellSize: CGSize { fonts.cellSize }
    public var font: CTFont { fonts.regular.font }

    private var baseline: CGFloat { fonts.baseline }
    private var underlinePosition: CGFloat { fonts.underlinePosition }
    private var lineThickness: CGFloat { fonts.lineThickness }
    private var strikePosition: CGFloat { fonts.strikePosition }

    public init(fonts: FontSet) {
        self.fonts = fonts
        shaper = Shaper(fonts: fonts)
    }

    /// One named font, or the user's fixed-pitch font (Settings › Fonts).
    /// Bold and italic come from the same family, or are synthesized.
    public convenience init(name: String? = nil, size: CGFloat = FontSet.defaultSize) {
        self.init(fonts: FontSet(name: name, size: size))
    }

    public func draw(_ snapshot: Model, in context: CGContext, size: CGSize, cursorVisible: Bool) {
        let defaults = snapshot.defaultColors
        context.saveGState()
        defer { context.restoreGState() }
        context.textMatrix = .identity
        context.setFillColor(.rgb(defaults.background))
        context.fill(CGRect(origin: .zero, size: size))

        guard let grid = snapshot.grids[1] else { return }
        let style = snapshot.cursorStyle
        var palette = Palette(model: snapshot, cursorAttrID: style.attrID)
        // A cursor highlight with blend=100 hides the cursor, as in nvim's TUI.
        // Plugins use it to hide the cursor while a picker or popup is open.
        let blendedAway = style.attrID != 0 && snapshot.highlights[style.attrID]?.blend == 100
        let showCursor = cursorVisible && !snapshot.busy && !blendedAway
        let cursor = showCursor ? cursorColumns(snapshot, grid) : (row: -1, cols: 0 ..< 0)
        // A block cursor recolors whole cells; a bar or underline is drawn on top.
        let blockCols = style.shape == .block ? cursor.cols : 0 ..< 0

        // Every background before any text, so a colored row below doesn't
        // cut off the descenders of the row above.
        for r in 0 ..< grid.height {
            let top = size.height - CGFloat(r) * cellSize.height
            drawBackgrounds(grid.rows[r], cursorCols: cursor.row == r ? blockCols : 0 ..< 0, top: top, palette: &palette, context: context)
        }
        for r in 0 ..< grid.height {
            let top = size.height - CGFloat(r) * cellSize.height
            drawText(grid.rows[r], cursorCols: cursor.row == r ? blockCols : 0 ..< 0, top: top, palette: &palette, context: context)
        }
        if style.shape != .block, !cursor.cols.isEmpty {
            let top = size.height - CGFloat(cursor.row) * cellSize.height
            let hlID = grid[cursor.row, cursor.cols.lowerBound].hlID
            drawBarCursor(style, cols: cursor.cols, top: top, color: palette.colors(hlID, cursor: true).background, context: context)
        }
    }

    /// A vertical bar at the left of the cell, or a horizontal bar along its
    /// bottom (across both halves of a wide character).
    private func drawBarCursor(_ style: CursorStyle, cols: Range<Int>, top: CGFloat, color: RGBColor, context: CGContext) {
        let fraction = CGFloat(style.cellPercentage) / 100
        let rect = cellRect(cols, top: top)
        context.setFillColor(.rgb(color))
        if style.shape == .vertical {
            context.fill(CGRect(x: rect.minX, y: rect.minY, width: max(1, (cellSize.width * fraction).rounded()), height: rect.height))
        } else {
            context.fill(CGRect(x: rect.minX, y: rect.minY, width: rect.width, height: max(1, (cellSize.height * fraction).rounded())))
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

    private func drawBackgrounds(_ row: [Cell], cursorCols: Range<Int>, top: CGFloat, palette: inout Palette, context: CGContext) {
        let defaultBackground = palette.defaults.background
        var col = 0
        while col < row.count {
            let bg = palette.colors(row[col].hlID, cursor: cursorCols.contains(col)).background
            var end = col + 1
            while end < row.count, palette.colors(row[end].hlID, cursor: cursorCols.contains(end)).background == bg {
                end += 1
            }
            if bg != defaultBackground {
                context.setFillColor(.rgb(bg))
                context.fill(cellRect(col ..< end, top: top))
            }
            col = end
        }
    }

    /// Draws glyphs and lines for runs of cells that share an hl id. A run
    /// also breaks at a block cursor, which draws in its own colors.
    private func drawText(_ row: [Cell], cursorCols: Range<Int>, top: CGFloat, palette: inout Palette, context: CGContext) {
        var col = 0
        while col < row.count {
            let hlID = row[col].hlID
            let inCursor = cursorCols.contains(col)
            var end = col + 1
            while end < row.count, row[end].hlID == hlID, cursorCols.contains(end) == inCursor { end += 1 }

            let attributes = palette.attributes(hlID)
            let colors = palette.colors(hlID, cursor: inCursor)
            drawGlyphs(row, col ..< end, attributes: attributes, color: colors.foreground, top: top, context: context)
            drawLines(col ..< end, attributes: attributes, colors: colors, top: top, context: context)
            col = end
        }
    }

    private func drawGlyphs(_ row: [Cell], _ cols: Range<Int>, attributes: HighlightAttributes, color: RGBColor,
                            top: CGFloat, context: CGContext) {
        // Take in the second half of a wide character that ends the run, so the
        // shaper knows the glyph has two cells.
        var end = cols.upperBound
        while end < row.count, row[end].text.isEmpty { end += 1 }
        // Box-drawing and block characters are drawn as shapes, so the font
        // sees blanks in their place.
        var boxCols: [Int] = []
        let texts = (cols.lowerBound ..< end).map { col in
            let text = row[col].text
            guard BoxDrawing.handles(text) else { return text }
            boxCols.append(col)
            return " "
        }
        if !boxCols.isEmpty { drawBoxes(row, boxCols, color: color, top: top, context: context) }
        let runs = shaper.shape(texts, bold: attributes.bold, italic: attributes.italic)
        guard !runs.isEmpty else { return }

        let left = CGFloat(cols.lowerBound) * cellSize.width
        let baselineY = top - baseline
        context.saveGState()
        defer { context.restoreGState() }
        context.setFillColor(.rgb(color))
        context.setStrokeColor(.rgb(color))
        for run in runs {
            context.saveGState()
            context.translateBy(x: left + run.origin.x, y: baselineY + run.origin.y)
            if run.scale != 1 { context.scaleBy(x: run.scale, y: run.scale) }
            if run.emboldenWidth > 0 {
                // Fake bold: fill, then stroke the outline to thicken it.
                context.setTextDrawingMode(.fillStroke)
                context.setLineWidth(run.emboldenWidth / run.scale)
            }
            CTFontDrawGlyphs(run.font, run.glyphs, run.positions, run.glyphs.count, context)
            context.restoreGState()
        }
    }

    private func drawBoxes(_ row: [Cell], _ cols: [Int], color: RGBColor, top: CGFloat, context: CGContext) {
        context.saveGState()
        defer { context.restoreGState() }
        context.setFillColor(.rgb(color))
        context.setStrokeColor(.rgb(color))
        context.setLineCap(.butt)
        for col in cols {
            let shapes = BoxDrawing.shapes(for: row[col].text, cell: cellSize, thickness: lineThickness)
            context.saveGState()
            // Cell coordinates with y going down, clipped to the cell.
            context.translateBy(x: CGFloat(col) * cellSize.width, y: top)
            context.scaleBy(x: 1, y: -1)
            context.clip(to: CGRect(origin: .zero, size: cellSize))
            for shape in shapes {
                switch shape {
                case let .rect(r):
                    context.fill(r)
                case let .fill(path):
                    context.addPath(path)
                    context.fillPath()
                case let .stroke(path, width):
                    context.setLineWidth(width)
                    context.addPath(path)
                    context.strokePath()
                case let .shade(r, alpha):
                    context.setAlpha(alpha)
                    context.fill(r)
                    context.setAlpha(1)
                }
            }
            context.restoreGState()
        }
    }

    private func drawLines(_ cols: Range<Int>, attributes: HighlightAttributes, colors: ResolvedColors,
                           top: CGFloat, context: CGContext) {
        guard attributes.underline != nil || attributes.strikethrough else { return }
        let x0 = CGFloat(cols.lowerBound) * cellSize.width
        let x1 = CGFloat(cols.upperBound) * cellSize.width
        let baselineY = top - baseline
        let t = lineThickness

        if attributes.strikethrough {
            context.setFillColor(.rgb(colors.foreground))
            // Whole-point origins put solid lines on pixel rows, so they draw crisp.
            context.fill(CGRect(x: x0, y: (baselineY + strikePosition - t / 2).rounded(), width: x1 - x0, height: t))
        }
        guard let style = attributes.underline else { return }

        // Keep the line inside the cell, even with fonts that put it very low.
        // A double underline needs room for its second line below the first.
        let bottom = top - cellSize.height
        let y = max(baselineY + underlinePosition, bottom + t * (style == .underdouble ? 3 : 2))
        context.saveGState()
        defer { context.restoreGState() }
        context.setFillColor(.rgb(colors.special))
        context.setStrokeColor(.rgb(colors.special))
        context.setLineWidth(t)

        switch style {
        case .underline:
            context.fill(CGRect(x: x0, y: (y - t / 2).rounded(), width: x1 - x0, height: t))
        case .underdouble:
            context.fill(CGRect(x: x0, y: (y - t / 2).rounded(), width: x1 - x0, height: t))
            context.fill(CGRect(x: x0, y: (y - t / 2).rounded() - 2 * t, width: x1 - x0, height: t))
        case .underdotted, .underdashed:
            context.setLineDash(phase: 0, lengths: style == .underdotted ? [t, t] : [3 * t, 2 * t])
            context.move(to: CGPoint(x: x0, y: y))
            context.addLine(to: CGPoint(x: x1, y: y))
            context.strokePath()
        case .undercurl:
            // A wave with one period per cell, between the underline and the cell bottom.
            let amplitude = max(t, min(2 * t, (y - bottom) / 2))
            let mid = y - amplitude / 2
            let period = cellSize.width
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
