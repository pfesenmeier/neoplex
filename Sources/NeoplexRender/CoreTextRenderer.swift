import CoreGraphics
import CoreText
import Foundation
import NeoplexCore

/// Draws the grid with plain CoreText, one row at a time.
///
/// Correct before fast: every frame redraws the whole grid. Each glyph is
/// placed at the x of the cell it belongs to, so a font's own advances never
/// move a column. Ligatures are off until M5 shapes runs properly.
public final class CoreTextRenderer: Renderer {
    public let cellSize: CGSize
    public var font: CTFont { regular }

    private let regular: CTFont
    private let bold: CTFont
    private let italic: CTFont
    private let boldItalic: CTFont
    /// Distance from the top of a cell down to the baseline.
    private let baseline: CGFloat
    /// Shifts each glyph so the font's own advance sits centered in the
    /// rounded cell, instead of hanging over its right edge.
    private let glyphInset: CGFloat
    private let underlinePosition: CGFloat
    private let lineThickness: CGFloat
    private let strikePosition: CGFloat

    /// - Parameter font: the regular face. Bold and italic faces come from
    ///   the same family; when the family has none, the regular face is used.
    public init(font: CTFont) {
        regular = font
        bold = CTFontCreateCopyWithSymbolicTraits(font, 0, nil, .traitBold, .traitBold) ?? font
        italic = CTFontCreateCopyWithSymbolicTraits(font, 0, nil, .traitItalic, .traitItalic) ?? font
        boldItalic = CTFontCreateCopyWithSymbolicTraits(font, 0, nil, [.traitBold, .traitItalic], [.traitBold, .traitItalic]) ?? bold

        var glyph = CGGlyph(0)
        var m: UniChar = 0x4D // "M"
        CTFontGetGlyphsForCharacters(font, &m, &glyph, 1)
        var advance = CGSize.zero
        CTFontGetAdvancesForGlyphs(font, .horizontal, &glyph, &advance, 1)

        let ascent = CTFontGetAscent(font)
        let descent = CTFontGetDescent(font)
        let leading = CTFontGetLeading(font)
        let height = (ascent + descent + leading).rounded(.up)
        // Whole points, so every cell edge falls on a pixel boundary at 1x and
        // 2x alike. Otherwise backgrounds blend into a faint seam where two
        // cells meet. Nearest, not up: rounding up opens visible gaps between
        // letters (Menlo 14 goes from 8.43 to 9).
        cellSize = CGSize(width: max(1, advance.width.rounded()), height: height)
        glyphInset = (cellSize.width - advance.width) / 2
        baseline = (ascent + (height - ascent - descent) / 2).rounded()
        lineThickness = max(1, CTFontGetUnderlineThickness(font).rounded())
        underlinePosition = CTFontGetUnderlinePosition(font)
        strikePosition = CTFontGetXHeight(font) / 2
    }

    /// The user's fixed-pitch font (Settings › Fonts), or `name` when given.
    public convenience init(name: String? = nil, size: CGFloat = 13) {
        let font = name.map { CTFontCreateWithName($0 as CFString, size, nil) }
            ?? CTFontCreateUIFontForLanguage(.userFixedPitch, size, nil)
            ?? CTFontCreateWithName("Menlo" as CFString, size, nil)
        self.init(font: font)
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

        for r in 0 ..< grid.height {
            let top = size.height - CGFloat(r) * cellSize.height
            let row = grid.rows[r]
            let cursorCols = cursor.row == r ? blockCols : 0 ..< 0
            drawBackgrounds(row, cursorCols: cursorCols, top: top, palette: &palette, context: context)
            drawText(row, cursorCols: cursorCols, top: top, palette: &palette, context: context)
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
        // Build the run's string, remembering which column each UTF-16 unit came from.
        var text = ""
        var columnOfUnit: [Int] = []
        var startOfColumn: [Int: Int] = [:]
        for col in cols {
            let t = row[col].text
            guard !t.isEmpty, t != " " else { continue }
            startOfColumn[col] = columnOfUnit.count
            text += t
            columnOfUnit.append(contentsOf: repeatElement(col, count: t.utf16.count))
        }
        guard !text.isEmpty else { return }

        let font = font(for: attributes)
        let attributed = NSAttributedString(string: text, attributes: [
            NSAttributedString.Key(kCTFontAttributeName as String): font,
            NSAttributedString.Key(kCTLigatureAttributeName as String): 0,
        ])
        let line = CTLineCreateWithAttributedString(attributed)
        // Where CoreText put the first glyph of each column, to measure
        // combining marks and the like relative to their cell.
        var lineXOfColumn: [Int: CGFloat] = [:]
        for (col, unit) in startOfColumn {
            lineXOfColumn[col] = CTLineGetOffsetForStringIndex(line, unit, nil)
        }

        let baselineY = top - baseline
        context.setFillColor(.rgb(color))
        for case let run as CTRun in CTLineGetGlyphRuns(line) as NSArray {
            let count = CTRunGetGlyphCount(run)
            guard count > 0 else { continue }
            var glyphs = [CGGlyph](repeating: 0, count: count)
            var positions = [CGPoint](repeating: .zero, count: count)
            var indices = [CFIndex](repeating: 0, count: count)
            CTRunGetGlyphs(run, CFRange(), &glyphs)
            CTRunGetPositions(run, CFRange(), &positions)
            CTRunGetStringIndices(run, CFRange(), &indices)
            for i in 0 ..< count {
                let col = columnOfUnit[indices[i]]
                let offset = positions[i].x - (lineXOfColumn[col] ?? positions[i].x)
                positions[i] = CGPoint(x: CGFloat(col) * cellSize.width + glyphInset + offset, y: baselineY + positions[i].y)
            }
            // A run uses a fallback font when the main one lacks a glyph.
            let runAttributes = CTRunGetAttributes(run) as NSDictionary
            let runFont = runAttributes[kCTFontAttributeName as String].map { $0 as! CTFont } ?? font
            CTFontDrawGlyphs(runFont, glyphs, positions, count, context)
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

    private func font(for attributes: HighlightAttributes) -> CTFont {
        switch (attributes.bold, attributes.italic) {
        case (true, true): return boldItalic
        case (true, false): return bold
        case (false, true): return italic
        case (false, false): return regular
        }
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
