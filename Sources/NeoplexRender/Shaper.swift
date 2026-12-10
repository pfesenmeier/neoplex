import CoreGraphics
import CoreText
import Foundation
import NeoplexCore

/// Glyphs to draw with one font, already placed on the grid.
public struct GlyphRun: @unchecked Sendable {
    /// Unique to each run the shaper makes. The shaper hands out the same
    /// run again for the same cells, so a backend can cache work per run.
    public let id = GlyphRun.nextID()
    public let font: CTFont
    public var glyphs: [CGGlyph] = []
    /// Relative to `origin`: x in points, y up from the baseline.
    public var positions: [CGPoint] = []
    /// Where the run starts: x from the left edge of the shaped cells, y 0
    /// (the baseline).
    public var origin: CGPoint
    /// Below 1 when the glyphs were too wide for their cells and are drawn
    /// smaller, around `origin`.
    public var scale: CGFloat = 1
    /// See `FontFace.emboldenWidth`.
    public let emboldenWidth: CGFloat

    private nonisolated(unsafe) static var lastID = 0
    private static let idLock = NSLock()
    private static func nextID() -> Int {
        idLock.withLock {
            lastID += 1
            return lastID
        }
    }
}

/// Turns runs of cells into positioned glyph runs with CoreText.
///
/// The caller decides where a run starts and ends (cells sharing an hl id,
/// broken at the cursor), so a ligature never spans two highlights or the
/// cursor. Within a run, ligatures and contextual alternates are on.
///
/// The grid decides positions: each glyph sits in the cell its character
/// belongs to, whatever advance the font gives it. A glyph too wide for the
/// cells it has (an emoji nvim counts as one cell, a fallback font wider
/// than the main one) is scaled down to fit, never allowed to push columns.
///
/// Thread-safe: the cache is behind a lock.
public final class Shaper: @unchecked Sendable {
    public let fonts: FontSet

    private struct Key: Hashable {
        let texts: [String]
        let bold: Bool
        let italic: Bool
    }
    private let lock = NSLock()
    private var cache: [Key: [GlyphRun]] = [:]
    private static let cacheLimit = 8192

    public init(fonts: FontSet) {
        self.fonts = fonts
    }

    /// Shapes cells whose texts are `texts`, in order. An empty text is the
    /// second half of the wide character before it. Positions are relative
    /// to the left edge of the first cell.
    public func shape(_ texts: [String], bold: Bool, italic: Bool) -> [GlyphRun] {
        guard texts.contains(where: { !$0.isEmpty && $0 != " " }) else { return [] }
        let key = Key(texts: texts, bold: bold, italic: italic)
        if let hit = lock.withLock({ cache[key] }) { return hit }
        let runs = shapeUncached(texts, face: fonts.face(bold: bold, italic: italic))
        lock.withLock {
            // Rows change slowly; a full reset is simpler than tracking age.
            if cache.count >= Self.cacheLimit { cache.removeAll(keepingCapacity: true) }
            cache[key] = runs
        }
        return runs
    }

    private func shapeUncached(_ texts: [String], face: FontFace) -> [GlyphRun] {
        let cell = fonts.cellSize.width
        // Build the string, remembering which cell each UTF-16 unit came from.
        // Spaces are kept: dropping them would join "- >" into a "->" ligature.
        var text = ""
        var cellOfUnit: [Int] = []
        var startOfCell: [Int: Int] = [:]
        for (i, t) in texts.enumerated() where !t.isEmpty {
            startOfCell[i] = cellOfUnit.count
            text += t
            cellOfUnit.append(contentsOf: repeatElement(i, count: t.utf16.count))
        }

        let attributed = NSAttributedString(string: text, attributes: [
            NSAttributedString.Key(kCTFontAttributeName as String): face.font,
        ])
        let line = CTLineCreateWithAttributedString(attributed)
        // Where CoreText put each cell's first character, to measure combining
        // marks, kerning and the like relative to their cell.
        var lineXOfCell: [Int: CGFloat] = [:]
        for (i, unit) in startOfCell {
            lineXOfCell[i] = CTLineGetOffsetForStringIndex(line, unit, nil)
        }

        struct Placed {
            let font: CTFont
            let glyph: CGGlyph
            let cell: Int
            let offset: CGPoint
            let advance: CGFloat
        }
        var placed: [Placed] = []
        for case let run as CTRun in CTLineGetGlyphRuns(line) as NSArray {
            let count = CTRunGetGlyphCount(run)
            guard count > 0 else { continue }
            var glyphs = [CGGlyph](repeating: 0, count: count)
            var positions = [CGPoint](repeating: .zero, count: count)
            var advances = [CGSize](repeating: .zero, count: count)
            var indices = [CFIndex](repeating: 0, count: count)
            CTRunGetGlyphs(run, CFRange(), &glyphs)
            CTRunGetPositions(run, CFRange(), &positions)
            CTRunGetAdvances(run, CFRange(), &advances)
            CTRunGetStringIndices(run, CFRange(), &indices)
            // A run uses a fallback font when the main one lacks a glyph.
            let attributes = CTRunGetAttributes(run) as NSDictionary
            let font = attributes[kCTFontAttributeName as String].map { $0 as! CTFont } ?? face.font
            for g in 0 ..< count {
                let i = cellOfUnit[indices[g]]
                let x = positions[g].x - (lineXOfCell[i] ?? positions[g].x)
                placed.append(Placed(font: font, glyph: glyphs[g], cell: i,
                                     offset: CGPoint(x: x, y: positions[g].y), advance: advances[g].width))
            }
        }

        // The room each cell's glyphs have: up to the next cell that has
        // glyphs of its own. That is two cells for a wide character, and the
        // whole width of a ligature that took over the cells after it.
        let glyphCells = Array(Set(placed.map(\.cell))).sorted()
        var room: [Int: CGFloat] = [:]
        var width: [Int: CGFloat] = [:]
        for (n, i) in glyphCells.enumerated() {
            let next = n + 1 < glyphCells.count ? glyphCells[n + 1] : texts.count
            room[i] = CGFloat(next - i) * cell
        }
        for p in placed { width[p.cell, default: 0] += p.advance }

        // A little overhang is normal (Menlo 14 is 8.43 points in an 8 point
        // cell); more than that means the glyph belongs to a wider font.
        let tolerance = max(1, cell * 0.15)
        var runs: [GlyphRun] = []
        var scaledRunOfCell: [Int: Int] = [:]
        for p in placed {
            let available = room[p.cell] ?? cell
            let used = width[p.cell] ?? 0
            if used > available + tolerance {
                let scale = available / used
                if scaledRunOfCell[p.cell] == nil {
                    let x = CGFloat(p.cell) * cell + (available - used * scale) / 2
                    scaledRunOfCell[p.cell] = runs.count
                    runs.append(GlyphRun(font: p.font, origin: CGPoint(x: x, y: 0), scale: scale, emboldenWidth: face.emboldenWidth))
                }
                let r = scaledRunOfCell[p.cell]!
                if runs[r].font == p.font {
                    runs[r].glyphs.append(p.glyph)
                    runs[r].positions.append(p.offset)
                    continue
                }
                // A cluster mixing fonts is rare; it gets its own run with the same placement.
                var extra = GlyphRun(font: p.font, origin: runs[r].origin, scale: scale, emboldenWidth: face.emboldenWidth)
                extra.glyphs = [p.glyph]
                extra.positions = [p.offset]
                runs.append(extra)
                continue
            }
            let position = CGPoint(x: CGFloat(p.cell) * cell + fonts.glyphInset + p.offset.x, y: p.offset.y)
            if let last = runs.indices.last, runs[last].scale == 1, runs[last].font == p.font {
                runs[last].glyphs.append(p.glyph)
                runs[last].positions.append(position)
            } else {
                var run = GlyphRun(font: p.font, origin: .zero, emboldenWidth: face.emboldenWidth)
                run.glyphs = [p.glyph]
                run.positions = [position]
                runs.append(run)
            }
        }
        return runs
    }
}
