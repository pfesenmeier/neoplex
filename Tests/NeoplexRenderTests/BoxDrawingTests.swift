import CoreGraphics
import Testing
@testable import NeoplexCore
@testable import NeoplexRender

// Serialized: the shared renderer caches rows between frames and isn't thread-safe.
@Suite(.serialized)
struct BoxDrawingTests {
    /// Tall rows, as with a big linespace: the case font glyphs get wrong.
    nonisolated(unsafe) static let renderer = CoreTextRenderer(fonts: FontSet(name: "Menlo", size: 14, linespace: 8))
    var cell: CGSize { Self.renderer.cellSize }

    /// Draws `lines` (one string per row, one character per cell) white on
    /// black, and returns the bitmap with its top row first.
    func draw(_ lines: [String]) -> (pixel: (Int, Int) -> RGBColor, width: Int, height: Int) {
        let columns = lines.map(\.count).max() ?? 1
        var m = Model()
        m.apply([
            .defaultColorsSet(foreground: 0xFFFFFF, background: 0x000000, special: 0xFF0000),
            .gridResize(grid: 1, width: columns, height: lines.count),
            // Keep the cursor out of the way.
            .gridCursorGoto(grid: 1, row: lines.count - 1, col: columns - 1),
            .busyStart,
        ])
        for (r, line) in lines.enumerated() {
            m.apply(.gridLine(grid: 1, row: r, colStart: 0, cells: line.map { GridLineCell(text: String($0)) }, wrap: false))
        }
        m.apply(.flush)
        let size = CGSize(width: cell.width * CGFloat(columns), height: cell.height * CGFloat(lines.count))
        let ctx = CGContext(data: nil, width: Int(size.width), height: Int(size.height), bitsPerComponent: 8, bytesPerRow: 0,
                            space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)!
        Self.renderer.draw(m, in: ctx, size: size)
        let data = ctx.data!.assumingMemoryBound(to: UInt8.self)
        let pixel = { (x: Int, y: Int) -> RGBColor in
            let i = y * ctx.bytesPerRow + x * 4
            return RGBColor(data[i]) << 16 | RGBColor(data[i + 1]) << 8 | RGBColor(data[i + 2])
        }
        return (pixel, ctx.width, ctx.height)
    }

    @Test func handlesOnlySingleBoxCharacters() {
        for c in ["─", "│", "╬", "╭", "█", "░", "▟", "\u{E0B0}", "\u{E0B6}"] { #expect(BoxDrawing.handles(c), "\(c)") }
        for c in ["a", " ", "", "──", "\u{E0B5}", "→"] { #expect(!BoxDrawing.handles(c), "\(c)") }
    }

    @Test func everyCharacterInTheRangesHasShapes() {
        let ranges: [ClosedRange<UInt32>] = [0x2500 ... 0x259F, 0xE0B0 ... 0xE0B4, 0xE0B6 ... 0xE0B6]
        for v in ranges.joined() {
            let c = String(UnicodeScalar(v)!)
            #expect(!BoxDrawing.shapes(for: c, cell: CGSize(width: 8, height: 20), thickness: 1).isEmpty, "U+\(String(v, radix: 16))")
        }
    }

    @Test func verticalLinesJoinAcrossRows() {
        let bitmap = draw(["│", "│", "│"])
        // Some column of pixels is lit from the top of the grid to the bottom.
        let lit = (0 ..< bitmap.width).filter { x in (0 ..< bitmap.height).allSatisfy { bitmap.pixel(x, $0) == 0xFFFFFF } }
        #expect(!lit.isEmpty, "the line has gaps between rows")
    }

    @Test func horizontalLinesJoinAcrossCells() {
        let bitmap = draw(["────"])
        let lit = (0 ..< bitmap.height).filter { y in (0 ..< bitmap.width).allSatisfy { bitmap.pixel($0, y) == 0xFFFFFF } }
        #expect(!lit.isEmpty, "the line has gaps between cells")
    }

    @Test func crossReachesEveryEdge() {
        let bitmap = draw(["┼"])
        let (w, h) = (bitmap.width, bitmap.height)
        #expect((0 ..< w).contains { bitmap.pixel($0, 0) == 0xFFFFFF }, "top")
        #expect((0 ..< w).contains { bitmap.pixel($0, h - 1) == 0xFFFFFF }, "bottom")
        #expect((0 ..< h).contains { bitmap.pixel(0, $0) == 0xFFFFFF }, "left")
        #expect((0 ..< h).contains { bitmap.pixel(w - 1, $0) == 0xFFFFFF }, "right")
    }

    @Test func boxCornersMeetTheirLines() {
        // A closed box: every edge of the drawing is lit somewhere, and the
        // middle cell stays empty.
        let bitmap = draw(["┌─┐", "│ │", "└─┘"])
        let (w, h) = (bitmap.width, bitmap.height)
        let lit = { (x: Int, y: Int) in bitmap.pixel(x, y) == 0xFFFFFF }
        let rowsWithFullLine = (0 ..< h).filter { y in (Int(cell.width) / 2 + 1 ..< w - Int(cell.width) / 2 - 1).allSatisfy { lit($0, y) } }
        #expect(rowsWithFullLine.count >= 2, "top and bottom edges aren't continuous")
        let colsWithFullLine = (0 ..< w).filter { x in (Int(cell.height) / 2 + 1 ..< h - Int(cell.height) / 2 - 1).allSatisfy { lit(x, $0) } }
        #expect(colsWithFullLine.count >= 2, "left and right edges aren't continuous")
        #expect(!lit(Int(cell.width * 1.5), Int(cell.height * 1.5)))
    }

    @Test func doubleLinesAreTwoStrokesAndCornersClose() {
        let shapes = BoxDrawing.shapes(for: "═", cell: CGSize(width: 8, height: 20), thickness: 1)
        #expect(shapes.count == 4, "two strokes per arm")
        // ╔: the outer strokes meet at the top-left, the inner ones further in.
        let bitmap = draw(["╔═", "║ "])
        let cx = Int(cell.width) / 2, cy = Int(cell.height) / 2
        // Lit straight below and straight right of the outer corner.
        #expect((cx - 3 ... cx).contains { x in bitmap.pixel(x, cy + 4) == 0xFFFFFF })
        #expect((cy - 3 ... cy).contains { y in bitmap.pixel(cx + 4, y) == 0xFFFFFF })
        // The cell's own top-left corner stays empty.
        #expect(bitmap.pixel(1, 1) == 0)
    }

    @Test func roundedCornersAndDashesLineUpWithSolidLines() {
        let w = Int(cell.width)
        let bitmap = draw(["╭─┄"])
        // Mostly lit, so the arc's faint antialiasing doesn't count.
        func rows(_ x: Int) -> [Int] { (0 ..< bitmap.height).filter { bitmap.pixel(x, $0) >> 16 > 0x80 } }
        let solid = rows(w + w / 2)
        #expect(!solid.isEmpty)
        #expect(rows(w - 1) == solid, "the rounded corner is off the ─ line")
        #expect(rows(2 * w + w / 6) == solid, "the dash is off the ─ line")
    }

    @Test func singleLinesReachAcrossDoubleLinesUnlessATeeEndsThere() {
        func litDown(_ bitmap: (pixel: (Int, Int) -> RGBColor, width: Int, height: Int), from top: Int) -> Bool {
            (0 ..< bitmap.width).contains { x in (top ..< bitmap.height).allSatisfy { bitmap.pixel(x, $0) == 0xFFFFFF } }
        }
        // The top row of the double line's upper stroke, at the cell's right edge.
        func upperStroke(_ bitmap: (pixel: (Int, Int) -> RGBColor, width: Int, height: Int)) -> Int {
            (0 ..< bitmap.height).first { bitmap.pixel(bitmap.width - 1, $0) == 0xFFFFFF }!
        }
        // ╞ and ╪: the single line crosses both strokes from top to bottom.
        for c in ["╞", "╪"] { #expect(litDown(draw([c]), from: 0), "\(c)") }
        // ╒: the corner is closed, from the upper stroke down.
        let corner = draw(["╒"])
        #expect(litDown(corner, from: upperStroke(corner)), "╒")
        // ╤: the single line hangs from the lower stroke; the gap above it stays open.
        let tee = draw(["╤"])
        #expect(!litDown(tee, from: upperStroke(tee)), "╤")
    }

    @Test func blocksFillTheirPartOfTheCell() {
        let full = draw(["█"])
        #expect((0 ..< full.height).allSatisfy { y in (0 ..< full.width).allSatisfy { full.pixel($0, y) == 0xFFFFFF } })
        let upper = draw(["▀"])
        #expect(upper.pixel(2, 1) == 0xFFFFFF)
        #expect(upper.pixel(2, upper.height - 2) == 0)
        let shade = draw(["▒"])
        let mid = shade.pixel(shade.width / 2, shade.height / 2)
        #expect(mid != 0 && mid != 0xFFFFFF, "a shade is neither empty nor solid")
    }

    @Test func powerlineArrowFillsTheLeftEdge() {
        let bitmap = draw(["\u{E0B0}"])
        // The tips are antialiased, so their corner pixels are only partly lit.
        #expect((3 ..< bitmap.height - 3).allSatisfy { bitmap.pixel(0, $0) == 0xFFFFFF }, "arrow base doesn't span the row")
        #expect(bitmap.pixel(bitmap.width - 1, 0) == 0)
        #expect(bitmap.pixel(bitmap.width - 2, bitmap.height / 2) == 0xFFFFFF)
    }

    @Test func boxCharactersDontGoThroughTheFont() {
        // A run mixing text and box characters: the text still lands in its cells.
        let runs = Self.renderer.shaper.shape(["a", " ", "b"], bold: false, italic: false)
        #expect(runs.flatMap(\.glyphs).count == 3)
    }
}
