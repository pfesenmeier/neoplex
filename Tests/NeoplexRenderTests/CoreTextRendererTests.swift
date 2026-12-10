import CoreGraphics
import Testing
@testable import NeoplexCore
@testable import NeoplexRender

/// Draws snapshots into a bitmap and checks pixels, cell by cell.
// Serialized: the shared renderer caches rows between frames and isn't thread-safe.
@Suite(.serialized)
struct CoreTextRendererTests {
    /// One renderer for the whole suite: creating fonts asks macOS's font
    /// server, and many parallel requests can stall it.
    nonisolated(unsafe) static let shared = CoreTextRenderer(name: "Menlo", size: 14)
    var renderer: CoreTextRenderer { Self.shared }

    /// A 10x3 grid on a black background with white text.
    func model(_ extra: [RedrawEvent] = []) -> Model {
        var m = Model()
        m.apply([
            .defaultColorsSet(foreground: 0xFFFFFF, background: 0x000000, special: 0xFF0000),
            .gridResize(grid: 1, width: 10, height: 3),
            .gridCursorGoto(grid: 1, row: 2, col: 9),
        ] + extra + [.flush])
        return m
    }

    struct Bitmap {
        let context: CGContext
        let cell: CGSize
        let height: Int

        /// The color at a point inside cell (row, col), given as fractions of the cell.
        func pixel(row: Int, col: Int, fx: CGFloat = 0.5, fy: CGFloat = 0.5) -> RGBColor {
            let x = Int((CGFloat(col) + fx) * cell.width)
            // Bitmap memory starts at the top row.
            let y = Int((CGFloat(row) + fy) * cell.height)
            let data = context.data!.assumingMemoryBound(to: UInt8.self)
            let i = y * context.bytesPerRow + x * 4
            return RGBColor(data[i]) << 16 | RGBColor(data[i + 1]) << 8 | RGBColor(data[i + 2])
        }

        /// Every pixel of a cell, row by row, for comparing two drawings of it.
        func pixels(row: Int, col: Int) -> [RGBColor] {
            let x0 = Int((CGFloat(col) * cell.width).rounded(.up)), x1 = Int((CGFloat(col + 1) * cell.width).rounded(.down))
            let y0 = Int((CGFloat(row) * cell.height).rounded(.up)), y1 = Int((CGFloat(row + 1) * cell.height).rounded(.down))
            let data = context.data!.assumingMemoryBound(to: UInt8.self)
            var out: [RGBColor] = []
            for y in y0 ..< y1 {
                for x in x0 ..< x1 {
                    let i = y * context.bytesPerRow + x * 4
                    out.append(RGBColor(data[i]) << 16 | RGBColor(data[i + 1]) << 8 | RGBColor(data[i + 2]))
                }
            }
            return out
        }

        /// How many pixels in the cell are not `background`.
        func inked(row: Int, col: Int, background: RGBColor) -> Int {
            var n = 0
            for fy in stride(from: 0.05, to: 1, by: 0.1) {
                for fx in stride(from: 0.05, to: 1, by: 0.1) where pixel(row: row, col: col, fx: fx, fy: fy) != background {
                    n += 1
                }
            }
            return n
        }
    }

    func render(_ m: Model) -> Bitmap {
        let size = CGSize(width: renderer.cellSize.width * 10, height: renderer.cellSize.height * 3)
        let ctx = CGContext(
            data: nil, width: Int(size.width.rounded(.up)), height: Int(size.height.rounded(.up)),
            bitsPerComponent: 8, bytesPerRow: 0, space: CGColorSpace(name: CGColorSpace.sRGB)!,
            bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)!
        // Fill the bitmap exactly, so row 0 sits at the top.
        ctx.translateBy(x: 0, y: CGFloat(ctx.height) - size.height)
        renderer.draw(m, in: ctx, size: size)
        return Bitmap(context: ctx, cell: renderer.cellSize, height: ctx.height)
    }

    @Test func cellsAreWholePoints() {
        #expect(renderer.cellSize.width == renderer.cellSize.width.rounded())
        #expect(renderer.cellSize.height == renderer.cellSize.height.rounded())
    }

    @Test func adjacentBackgroundsMeetWithoutABlend() {
        var red = HighlightAttributes()
        red.background = 0xCC0000
        let bitmap = render(model([
            .hlAttrDefine(id: 1, attributes: red),
            .gridLine(grid: 1, row: 0, colStart: 3, cells: [GridLineCell(text: " ", hlID: 1, repeatCount: 3)], wrap: false),
        ]))
        // Every pixel of each cell is one color, edges included.
        for col in 2 ... 6 {
            let expected: RGBColor = (3 ..< 6).contains(col) ? 0xCC0000 : 0x000000
            #expect(bitmap.pixels(row: 0, col: col).allSatisfy { $0 == expected }, "column \(col) has blended pixels")
        }
    }

    @Test func backgroundsAndText() {
        var red = HighlightAttributes()
        red.background = 0xCC0000
        let bitmap = render(model([
            .hlAttrDefine(id: 1, attributes: red),
            .gridLine(grid: 1, row: 0, colStart: 0, cells: [GridLineCell(text: "M", hlID: 0), GridLineCell(text: " ", hlID: 1, repeatCount: 3)], wrap: false),
        ]))
        #expect(bitmap.inked(row: 0, col: 0, background: 0) > 0)
        #expect(bitmap.pixel(row: 0, col: 1) == 0xCC0000)
        #expect(bitmap.pixel(row: 0, col: 3) == 0xCC0000)
        #expect(bitmap.pixel(row: 0, col: 4) == 0x000000)
        #expect(bitmap.inked(row: 1, col: 0, background: 0) == 0)
    }

    @Test func cursorReversesItsCell() {
        let bitmap = render(model())
        // Cursor at (2, 9) on a blank default cell: filled with the foreground.
        #expect(bitmap.pixel(row: 2, col: 9) == 0xFFFFFF)
        #expect(bitmap.pixel(row: 2, col: 8) == 0x000000)
    }

    /// The cursor at (2, 9) in mode 0 drawn with `info`.
    func cursorModel(_ info: ModeInfo, _ extra: [RedrawEvent] = []) -> Model {
        model(extra + [.modeInfoSet(cursorStyleEnabled: true, modes: [info]), .modeChange(mode: "insert", index: 0)])
    }

    @Test func verticalCursorIsABarAtTheLeft() {
        var info = ModeInfo()
        info.cursorShape = .vertical
        info.cellPercentage = 25
        let bitmap = render(cursorModel(info))
        #expect(bitmap.pixel(row: 2, col: 9, fx: 0.05) == 0xFFFFFF)
        #expect(bitmap.pixel(row: 2, col: 9, fx: 0.6) == 0x000000)
        #expect(bitmap.pixel(row: 2, col: 9, fx: 0.95) == 0x000000)
    }

    @Test func horizontalCursorIsABarAlongTheBottom() {
        var info = ModeInfo()
        info.cursorShape = .horizontal
        info.cellPercentage = 20
        let bitmap = render(cursorModel(info))
        #expect(bitmap.pixel(row: 2, col: 9, fy: 0.95) == 0xFFFFFF)
        #expect(bitmap.pixel(row: 2, col: 9, fy: 0.5) == 0x000000)
        #expect(bitmap.pixel(row: 2, col: 9, fy: 0.05) == 0x000000)
    }

    @Test func cursorHighlightSetsTheColors() {
        var cursor = HighlightAttributes()
        cursor.background = 0x00CC00
        var info = ModeInfo()
        info.cursorShape = .block
        info.attrID = 3
        let bitmap = render(cursorModel(info, [.hlAttrDefine(id: 3, attributes: cursor)]))
        #expect(bitmap.pixel(row: 2, col: 9) == 0x00CC00)

        info.cursorShape = .vertical
        info.cellPercentage = 50
        let bar = render(cursorModel(info, [.hlAttrDefine(id: 3, attributes: cursor)]))
        #expect(bar.pixel(row: 2, col: 9, fx: 0.1) == 0x00CC00)
        #expect(bar.pixel(row: 2, col: 9, fx: 0.9) == 0x000000)
    }

    @Test func reverseCursorHighlightReversesTheCell() {
        var cursor = HighlightAttributes()
        cursor.reverse = true
        var info = ModeInfo()
        info.cursorShape = .block
        info.attrID = 3
        let bitmap = render(cursorModel(info, [.hlAttrDefine(id: 3, attributes: cursor)]))
        #expect(bitmap.pixel(row: 2, col: 9) == 0xFFFFFF)

        // Colors on a reversed cursor highlight are ignored too.
        cursor.background = 0x00CC00
        let colored = render(cursorModel(info, [.hlAttrDefine(id: 3, attributes: cursor)]))
        #expect(colored.pixel(row: 2, col: 9) == 0xFFFFFF)
    }

    @Test func fullyBlendedCursorHighlightHidesTheCursor() {
        var cursor = HighlightAttributes()
        cursor.background = 0x00CC00
        cursor.blend = 100
        var info = ModeInfo()
        info.attrID = 3
        for shape in [ModeInfo.CursorShape.block, .vertical] {
            info.cursorShape = shape
            info.cellPercentage = 50
            let bitmap = render(cursorModel(info, [.hlAttrDefine(id: 3, attributes: cursor)]))
            #expect(bitmap.pixel(row: 2, col: 9, fx: 0.1) == 0x000000)
        }

        // Partial blend still shows it.
        cursor.blend = 50
        info.cursorShape = .block
        let shown = render(cursorModel(info, [.hlAttrDefine(id: 3, attributes: cursor)]))
        #expect(shown.pixel(row: 2, col: 9) == 0x00CC00)
    }

    @Test func cursorHiddenWhenBlinkedOffOrBusy() {
        func draw(_ m: Model, visible: Bool) -> Bitmap {
            let bitmap = render(m)
            bitmap.context.clear(CGRect(x: 0, y: 0, width: bitmap.context.width, height: bitmap.context.height))
            let size = CGSize(width: renderer.cellSize.width * 10, height: renderer.cellSize.height * 3)
            renderer.draw(m, in: bitmap.context, size: size, cursorVisible: visible)
            return bitmap
        }
        #expect(draw(model(), visible: false).pixel(row: 2, col: 9) == 0x000000)
        #expect(draw(model([.busyStart]), visible: true).pixel(row: 2, col: 9) == 0x000000)
        #expect(draw(model([.busyStart, .busyStop]), visible: true).pixel(row: 2, col: 9) == 0xFFFFFF)
    }

    @Test func gridSizeFitsWholeCells() {
        let cell = renderer.cellSize
        #expect(renderer.gridSize(fitting: CGSize(width: cell.width * 80, height: cell.height * 24)) == (80, 24))
        #expect(renderer.gridSize(fitting: CGSize(width: cell.width * 80 - 1, height: cell.height * 24 + 1)) == (79, 24))
        #expect(renderer.gridSize(fitting: .zero) == (1, 1))
    }

    @Test func reverseAttributeSwapsColors() {
        var rev = HighlightAttributes()
        rev.reverse = true
        rev.foreground = 0x00FF00
        let bitmap = render(model([
            .hlAttrDefine(id: 2, attributes: rev),
            .gridLine(grid: 1, row: 1, colStart: 0, cells: [GridLineCell(text: " ", hlID: 2)], wrap: false),
        ]))
        #expect(bitmap.pixel(row: 1, col: 0) == 0x00FF00)
    }

    @Test func wideCharacterStaysInItsTwoCells() {
        let bitmap = render(model([
            .gridLine(grid: 1, row: 0, colStart: 2, cells: [GridLineCell(text: "漢", hlID: 0), GridLineCell(text: ""), GridLineCell(text: "x")], wrap: false),
        ]))
        #expect(bitmap.inked(row: 0, col: 2, background: 0) + bitmap.inked(row: 0, col: 3, background: 0) > 0)
        #expect(bitmap.inked(row: 0, col: 1, background: 0) == 0)
        // "x" lands in column 4, whatever advance the fallback font gave 漢.
        #expect(bitmap.inked(row: 0, col: 4, background: 0) > 0)
        #expect(bitmap.inked(row: 0, col: 5, background: 0) == 0)
    }

    @Test func cursorOnAWideCharacterCoversBothCells() {
        let bitmap = render(model([
            .gridLine(grid: 1, row: 0, colStart: 2, cells: [GridLineCell(text: "漢", hlID: 0), GridLineCell(text: "")], wrap: false),
            .gridCursorGoto(grid: 1, row: 0, col: 2),
        ]))
        // Corners, where the glyph doesn't reach: the reversed background.
        #expect(bitmap.pixel(row: 0, col: 2, fx: 0.05, fy: 0.05) == 0xFFFFFF)
        #expect(bitmap.pixel(row: 0, col: 3, fx: 0.95, fy: 0.95) == 0xFFFFFF)
        #expect(bitmap.pixel(row: 0, col: 4) == 0x000000)
        #expect(bitmap.pixel(row: 0, col: 1) == 0x000000)
    }

    @Test func combiningMarkStaysInItsCell() {
        let bitmap = render(model([
            .gridLine(grid: 1, row: 0, colStart: 1, cells: [GridLineCell(text: "e\u{301}", hlID: 0), GridLineCell(text: "x")], wrap: false),
        ]))
        #expect(bitmap.inked(row: 0, col: 0, background: 0) == 0)
        #expect(bitmap.inked(row: 0, col: 1, background: 0) > 0)
        // "x" still lands in column 2, right after the one-cell é.
        #expect(bitmap.inked(row: 0, col: 2, background: 0) > 0)
        #expect(bitmap.inked(row: 0, col: 3, background: 0) == 0)
    }

    @Test func boldAndItalicUseTheirOwnFaces() {
        func drawM(bold: Bool, italic: Bool) -> [RGBColor] {
            var attrs = HighlightAttributes()
            attrs.bold = bold
            attrs.italic = italic
            return render(model([
                .hlAttrDefine(id: 4, attributes: attrs),
                .gridLine(grid: 1, row: 0, colStart: 0, cells: [GridLineCell(text: "M", hlID: 4)], wrap: false),
            ])).pixels(row: 0, col: 0)
        }
        let faces = [drawM(bold: false, italic: false), drawM(bold: true, italic: false),
                     drawM(bold: false, italic: true), drawM(bold: true, italic: true)]
        #expect(Set(faces.map { $0.description }).count == 4, "some faces drew the same glyph")
        // Bold has more ink than regular.
        #expect(faces[1].filter { $0 != 0 }.count > faces[0].filter { $0 != 0 }.count)
    }

    @Test func strikethroughCrossesTheMiddleInTheForeground() {
        var attrs = HighlightAttributes()
        attrs.strikethrough = true
        attrs.foreground = 0x00FF00
        let bitmap = render(model([
            .hlAttrDefine(id: 5, attributes: attrs),
            .gridLine(grid: 1, row: 1, colStart: 0, cells: [GridLineCell(text: " ", hlID: 5, repeatCount: 3)], wrap: false),
        ]))
        for col in 0 ..< 3 {
            let hits = stride(from: 0.3, to: 0.8, by: 0.02).filter { bitmap.pixel(row: 1, col: col, fy: $0) == 0x00FF00 }
            #expect(!hits.isEmpty, "no strike line in column \(col)")
        }
        #expect(bitmap.inked(row: 1, col: 3, background: 0) == 0)
    }

    @Test func everyUnderlineStyleDrawsInTheSpecialColor() {
        for style in [HighlightAttributes.Underline.underline, .undercurl, .underdouble, .underdotted, .underdashed] {
            var attrs = HighlightAttributes()
            attrs.underline = style
            attrs.special = 0x0000FF
            let bitmap = render(model([
                .hlAttrDefine(id: 3, attributes: attrs),
                .gridLine(grid: 1, row: 0, colStart: 0, cells: [GridLineCell(text: " ", hlID: 3, repeatCount: 4)], wrap: false),
            ]))
            var blue = 0
            for col in 0 ..< 4 {
                for fy in stride(from: 0.5, to: 1, by: 0.02) where bitmap.pixel(row: 0, col: col, fx: 0.5, fy: fy) != 0 {
                    blue += 1
                }
            }
            #expect(blue > 0, "\(style) drew nothing")
            // Every pixel, not a sample grid: a spill can be a single pixel row.
            #expect(bitmap.pixels(row: 1, col: 0).allSatisfy { $0 == 0 }, "\(style) spilled into the next row")
        }
    }

    @Test func emojiStaysInsideItsTwoCells() {
        let bitmap = render(model([
            .gridLine(grid: 1, row: 1, colStart: 2, cells: [GridLineCell(text: "😀"), GridLineCell(text: ""), GridLineCell(text: " ")], wrap: false),
        ]))
        #expect(bitmap.inked(row: 1, col: 2, background: 0) + bitmap.inked(row: 1, col: 3, background: 0) > 0)
        #expect(bitmap.pixels(row: 1, col: 1).allSatisfy { $0 == 0 }, "spilled left")
        #expect(bitmap.pixels(row: 1, col: 4).allSatisfy { $0 == 0 }, "spilled right")
    }

    @Test func descendersShowOverAColoredRowBelow() {
        // With negative linespace the "g" reaches into row 1, whose background
        // is drawn before any text, so the descender stays visible.
        let tight = CoreTextRenderer(fonts: FontSet(name: "Menlo", size: 14, linespace: -6))
        var red = HighlightAttributes()
        red.background = 0xCC0000
        let m = model([
            .hlAttrDefine(id: 1, attributes: red),
            .gridLine(grid: 1, row: 0, colStart: 0, cells: [GridLineCell(text: "g", repeatCount: 10)], wrap: false),
            .gridLine(grid: 1, row: 1, colStart: 0, cells: [GridLineCell(text: " ", hlID: 1, repeatCount: 10)], wrap: false),
        ])
        let size = CGSize(width: tight.cellSize.width * 10, height: tight.cellSize.height * 3)
        let ctx = CGContext(data: nil, width: Int(size.width), height: Int(size.height), bitsPerComponent: 8, bytesPerRow: 0,
                            space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)!
        tight.draw(m, in: ctx, size: size)
        let bitmap = Bitmap(context: ctx, cell: tight.cellSize, height: ctx.height)
        let row1 = bitmap.pixels(row: 1, col: 4)
        #expect(row1.contains { $0 != 0xCC0000 }, "descender hidden under the next row")
    }

    @Test func syntheticBoldAddsInk() {
        let monaco = CoreTextRenderer(fonts: FontSet(name: "Monaco", size: 14))
        func ink(bold: Bool) -> Int {
            var attrs = HighlightAttributes()
            attrs.bold = bold
            let m = model([
                .hlAttrDefine(id: 4, attributes: attrs),
                .gridLine(grid: 1, row: 0, colStart: 0, cells: [GridLineCell(text: "M", hlID: 4)], wrap: false),
            ])
            let size = CGSize(width: monaco.cellSize.width * 10, height: monaco.cellSize.height * 3)
            let ctx = CGContext(data: nil, width: Int(size.width), height: Int(size.height), bitsPerComponent: 8, bytesPerRow: 0,
                                space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)!
            monaco.draw(m, in: ctx, size: size)
            return Bitmap(context: ctx, cell: monaco.cellSize, height: ctx.height).pixels(row: 0, col: 0).filter { $0 != 0 }.count
        }
        #expect(ink(bold: true) > ink(bold: false))
    }
}
