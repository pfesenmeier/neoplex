import CoreGraphics
import CoreText
import Foundation
import NeoplexCore

/// Draws the grid with plain CoreText, and is the reference the Metal
/// backend is compared against.
///
/// Correct before fast: every frame redraws the whole grid. Text goes
/// through the `Shaper`, which places each glyph in the cell it belongs to,
/// so a font's own advances never move a column.
public final class CoreTextRenderer: Renderer {
    public let fonts: FontSet
    public let shaper: Shaper
    public var cellSize: CGSize { fonts.cellSize }
    public var font: CTFont { fonts.regular.font }
    public var backgroundAlpha: CGFloat = 1
    private let builder: FrameBuilder

    public init(fonts: FontSet) {
        self.fonts = fonts
        shaper = Shaper(fonts: fonts)
        builder = FrameBuilder(fonts: fonts, shaper: shaper)
    }

    /// One named font, or the user's fixed-pitch font (Settings › Fonts).
    /// Bold and italic come from the same family, or are synthesized.
    public convenience init(name: String? = nil, size: CGFloat = FontSet.defaultSize) {
        self.init(fonts: FontSet(name: name, size: size))
    }

    public func draw(_ snapshot: Model, in context: CGContext, size: CGSize, cursor: CursorDrawing) {
        paint(builder.frame(snapshot, size: size, cursor: cursor, backgroundAlpha: backgroundAlpha), in: context)
    }

    /// Draws a frame's ops in order.
    func paint(_ frame: Frame, in context: CGContext) {
        context.saveGState()
        defer { context.restoreGState() }
        context.textMatrix = .identity
        let area = CGRect(origin: .zero, size: frame.size)
        if frame.backgroundAlpha < 1 {
            // Replace what is there, so the translucent background isn't
            // stacked on top of the last frame.
            context.clear(area)
            context.setFillColor(CGColor.rgb(frame.background).copy(alpha: frame.backgroundAlpha)!)
        } else {
            context.setFillColor(.rgb(frame.background))
        }
        context.fill(area)
        for op in frame.ops { paint(op, in: context) }
    }

    private func paint(_ op: Frame.Op, in context: CGContext) {
        switch op {
        case let .fill(rect, color):
            context.setFillColor(.rgb(color))
            context.fill(rect)
        case let .glyphs(run, origin, color):
            drawRun(run, origin: origin, color: color, context: context)
        case let .box(text, cell, color):
            context.saveGState()
            context.setFillColor(.rgb(color))
            context.setStrokeColor(.rgb(color))
            // Cell coordinates with y going down.
            context.translateBy(x: cell.minX, y: cell.maxY)
            context.scaleBy(x: 1, y: -1)
            BoxDrawing.draw(text, cell: cell.size, thickness: fonts.lineThickness, in: context)
            context.restoreGState()
        case let .pattern(pattern, color):
            context.saveGState()
            context.setStrokeColor(.rgb(color))
            pattern.stroke(in: context)
            context.restoreGState()
        case let .faded(op, alpha):
            context.saveGState()
            context.setAlpha(alpha)
            paint(op, in: context)
            context.restoreGState()
        }
    }

    private func drawRun(_ run: GlyphRun, origin: CGPoint, color: RGBColor, context: CGContext) {
        context.saveGState()
        defer { context.restoreGState() }
        context.setFillColor(.rgb(color))
        context.setStrokeColor(.rgb(color))
        context.translateBy(x: origin.x + run.origin.x, y: origin.y + run.origin.y)
        if run.scale != 1 { context.scaleBy(x: run.scale, y: run.scale) }
        if run.emboldenWidth > 0 {
            // Fake bold: fill, then stroke the outline to thicken it.
            context.setTextDrawingMode(.fillStroke)
            context.setLineWidth(run.emboldenWidth / run.scale)
        }
        CTFontDrawGlyphs(run.font, run.glyphs, run.positions, run.glyphs.count, context)
    }
}
