import CoreGraphics
import Foundation
import ImageIO
import Metal
import Testing
import UniformTypeIdentifiers
@testable import NeoplexCore
@testable import NeoplexRender

/// Draws the same snapshots with CoreText and with Metal and diffs the
/// pixels. CoreText is the reference.
///
/// On a failure the three images (CoreText, Metal and a diff) are written
/// to `.build/render-diffs/` for a look.
@Suite(.serialized, .enabled(if: MTLCreateSystemDefaultDevice() != nil, "no Metal device"))
struct MetalRendererTests {
    static let fonts = FontSet(name: "Menlo", size: 14)
    nonisolated(unsafe) static let coreText = CoreTextRenderer(fonts: fonts)
    nonisolated(unsafe) static let metal = MetalRenderer(fonts: fonts)!

    static let fixtures = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
        .appendingPathComponent("fixtures/replay")
    static let diffs = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
        .appendingPathComponent(".build/render-diffs")

    /// How two drawings of the same frame differ.
    struct Difference {
        /// The largest difference in any one channel, 0–255.
        var maximum = 0
        /// Pixels where some channel differs by more than `threshold`.
        var pixels = 0
        var total = 0
        var fraction: Double { total == 0 ? 0 : Double(pixels) / Double(total) }
    }

    /// Glyph edges can come out a step or two apart (antialiasing at a
    /// quarter-pixel pen position); anything past this counts as a different pixel.
    static let threshold = 24

    static func bitmap(width: Int, height: Int) -> CGContext {
        CGContext(data: nil, width: width, height: height, bitsPerComponent: 8, bytesPerRow: width * 4,
                  space: CGColorSpace(name: CGColorSpace.sRGB)!,
                  bitmapInfo: CGImageAlphaInfo.noneSkipFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue)!
    }

    /// CoreText drawn at `scale`, as a Retina window would.
    static func coreTextImage(_ model: Model, size: CGSize, scale: CGFloat, renderer: CoreTextRenderer = coreText,
                              cursor: CursorDrawing = .visible) -> CGContext {
        let ctx = bitmap(width: Int(size.width * scale), height: Int(size.height * scale))
        ctx.scaleBy(x: scale, y: scale)
        renderer.draw(model, in: ctx, size: size, cursor: cursor)
        return ctx
    }

    /// Metal's frame copied into a bitmap laid out like CoreText's.
    static func metalImage(_ model: Model, size: CGSize, scale: CGFloat, renderer: MetalRenderer = metal,
                           cursor: CursorDrawing = .visible) throws -> CGContext {
        let image = try #require(renderer.image(model, size: size, scale: scale, cursor: cursor))
        let ctx = bitmap(width: image.width, height: image.height)
        ctx.draw(image, in: CGRect(x: 0, y: 0, width: image.width, height: image.height))
        return ctx
    }

    /// The difference, and an image of it: differing pixels in red over a
    /// dimmed copy of `a`.
    static func compare(_ a: CGContext, _ b: CGContext, name: String) -> (Difference, CGContext) {
        var d = Difference()
        guard a.width == b.width, a.height == b.height else {
            Issue.record("\(name): sizes differ, \(a.width)x\(a.height) and \(b.width)x\(b.height)")
            return (Difference(maximum: 255, pixels: 1, total: 1), a)
        }
        let pa = a.data!.assumingMemoryBound(to: UInt8.self), pb = b.data!.assumingMemoryBound(to: UInt8.self)
        let diff = bitmap(width: a.width, height: a.height)
        let pd = diff.data!.assumingMemoryBound(to: UInt8.self)
        for y in 0 ..< a.height {
            for x in 0 ..< a.width {
                let i = y * a.bytesPerRow + x * 4
                var worst = 0
                // BGRX: skip the unused fourth byte.
                for c in 0 ..< 3 { worst = max(worst, abs(Int(pa[i + c]) - Int(pb[i + c]))) }
                d.maximum = max(d.maximum, worst)
                d.total += 1
                if worst > threshold { d.pixels += 1 }
                let j = y * diff.bytesPerRow + x * 4
                // Differences in red over a dimmed copy of the reference.
                pd[j] = pa[i] / 4
                pd[j + 1] = pa[i + 1] / 4
                pd[j + 2] = worst > threshold ? 255 : UInt8(min(255, Int(pa[i + 2]) / 4 + worst * 4))
            }
        }
        return (d, diff)
    }

    static func save(_ ctx: CGContext, _ name: String) {
        try? FileManager.default.createDirectory(at: diffs, withIntermediateDirectories: true)
        let url = diffs.appendingPathComponent(name + ".png")
        guard let image = ctx.makeImage(),
              let dest = CGImageDestinationCreateWithURL(url as CFURL, UTType.png.identifier as CFString, 1, nil) else { return }
        CGImageDestinationAddImage(dest, image, nil)
        CGImageDestinationFinalize(dest)
    }

    /// Fails when more than `allowed` of the pixels differ, and saves the images.
    static func expectSame(_ model: Model, size: CGSize, name: String, allowed: Double = 0.0001,
                           coreText ct: CoreTextRenderer = coreText, metal mt: MetalRenderer = metal,
                           cursor: CursorDrawing = .visible) throws {
        for scale: CGFloat in [1, 2] {
            let a = coreTextImage(model, size: size, scale: scale, renderer: ct, cursor: cursor)
            let b = try metalImage(model, size: size, scale: scale, renderer: mt, cursor: cursor)
            let (d, diff) = compare(a, b, name: name)
            let label = "\(name)@\(Int(scale))x"
            if d.fraction > allowed || ProcessInfo.processInfo.environment["NEOPLEX_SAVE_RENDERS"] != nil {
                save(a, label + "-coretext")
                save(b, label + "-metal")
                save(diff, label + "-diff")
            }
            print("\(label): \(d.pixels)/\(d.total) pixels differ, max \(d.maximum)")
            #expect(d.fraction <= allowed, "\(label): \(d.pixels) of \(d.total) pixels differ (max \(d.maximum)); see \(diffs.path)")
        }
    }

    // MARK: Scenes

    static func model(width: Int = 40, height: Int = 8, _ events: [RedrawEvent]) -> Model {
        var m = Model()
        m.apply([
            .defaultColorsSet(foreground: 0xD8D8D8, background: 0x1E1E2E, special: 0xFF0000),
            .gridResize(grid: 1, width: width, height: height),
            .gridCursorGoto(grid: 1, row: 0, col: 0),
        ] + events + [.flush])
        return m
    }

    static func size(_ m: Model) -> CGSize {
        let grid = m.grids[1]!
        return CGSize(width: fonts.cellSize.width * CGFloat(grid.width), height: fonts.cellSize.height * CGFloat(grid.height))
    }

    static func line(_ row: Int, _ text: String, hl: Int = 0, col: Int = 0) -> RedrawEvent {
        .gridLine(grid: 1, row: row, colStart: col, cells: text.map { GridLineCell(text: String($0), hlID: hl) }, wrap: false)
    }

    static func attrs(_ f: (inout HighlightAttributes) -> Void) -> HighlightAttributes {
        var a = HighlightAttributes()
        f(&a)
        return a
    }

    @Test func plainText() throws {
        let m = Self.model([
            Self.line(0, "func draw(_ snapshot: Model) -> Bool {"),
            Self.line(1, "    let x = 0x1F; // comment, gjpqy |"),
            Self.line(2, "ABCDEFGHIJKLMNOPQRSTUVWXYZ 0123456789"),
            Self.line(3, "abcdefghijklmnopqrstuvwxyz !@#$%^&*()"),
        ])
        try Self.expectSame(m, size: Self.size(m), name: "plain")
    }

    @Test func highlights() throws {
        let m = Self.model([
            .hlAttrDefine(id: 1, attributes: Self.attrs { $0.foreground = 0xF38BA8; $0.bold = true }),
            .hlAttrDefine(id: 2, attributes: Self.attrs { $0.foreground = 0xA6E3A1; $0.italic = true }),
            .hlAttrDefine(id: 3, attributes: Self.attrs { $0.background = 0x45475A; $0.foreground = 0xF9E2AF }),
            .hlAttrDefine(id: 4, attributes: Self.attrs { $0.reverse = true }),
            .hlAttrDefine(id: 5, attributes: Self.attrs { $0.bold = true; $0.italic = true; $0.foreground = 0x89B4FA }),
            Self.line(0, "bold text here", hl: 1),
            Self.line(1, "italic text here", hl: 2),
            Self.line(2, " selected region ", hl: 3, col: 4),
            Self.line(3, "reversed", hl: 4),
            Self.line(4, "bold italic", hl: 5),
            .gridCursorGoto(grid: 1, row: 5, col: 3),
        ])
        try Self.expectSame(m, size: Self.size(m), name: "highlights")
    }

    @Test func lines() throws {
        var events: [RedrawEvent] = []
        let styles: [HighlightAttributes.Underline] = [.underline, .undercurl, .underdouble, .underdotted, .underdashed]
        for (i, style) in styles.enumerated() {
            events.append(.hlAttrDefine(id: 10 + i, attributes: Self.attrs { $0.underline = style; $0.special = 0xF38BA8 }))
            events.append(Self.line(i, "\(style.rawValue) spelled wrng", hl: 10 + i))
        }
        events.append(.hlAttrDefine(id: 20, attributes: Self.attrs { $0.strikethrough = true }))
        events.append(Self.line(5, "struck out", hl: 20))
        let m = Self.model(width: 120, events)
        try Self.expectSame(m, size: Self.size(m), name: "lines")
    }

    @Test func wideAndEmoji() throws {
        let m = Self.model([
            .gridLine(grid: 1, row: 0, colStart: 0, cells: [
                GridLineCell(text: "漢"), GridLineCell(text: ""), GridLineCell(text: "字"), GridLineCell(text: ""),
                GridLineCell(text: " "), GridLineCell(text: "😀"), GridLineCell(text: ""), GridLineCell(text: "x"),
                GridLineCell(text: "é"), GridLineCell(text: "ñ"),
            ], wrap: false),
            Self.line(1, "=> -> != == <= >= ||"),
        ])
        try Self.expectSame(m, size: Self.size(m), name: "wide")
    }

    @Test func boxDrawing() throws {
        let m = Self.model([
            Self.line(0, "┌──┬──┐ ╭──╮ ┏━━┓ ╔══╗"),
            Self.line(1, "│  │  │ │  │ ┃  ┃ ║  ║"),
            Self.line(2, "└──┴──┘ ╰──╯ ┗━━┛ ╚══╝"),
            Self.line(3, "█▓▒░ ▀▄▌▐ ╱╲╳ ┄┅┆┇"),
            .hlAttrDefine(id: 1, attributes: Self.attrs { $0.background = 0x89B4FA; $0.foreground = 0x1E1E2E }),
            Self.line(4, " NORMAL \u{E0B0}\u{E0B2}\u{E0B4}\u{E0B6} ", hl: 1),
        ])
        try Self.expectSame(m, size: Self.size(m), name: "box")
    }

    @Test func cursorShapes() throws {
        for (name, shape) in [("block", ModeInfo.CursorShape.block), ("vertical", .vertical), ("horizontal", .horizontal)] {
            var info = ModeInfo()
            info.cursorShape = shape
            info.cellPercentage = 25
            let m = Self.model([
                Self.line(0, "cursor here"),
                .gridCursorGoto(grid: 1, row: 0, col: 3),
                .modeInfoSet(cursorStyleEnabled: true, modes: [info]),
                .modeChange(mode: "normal", index: 0),
            ])
            try Self.expectSame(m, size: Self.size(m), name: "cursor-\(name)")
        }
    }

    /// A cursor fading out as it blinks, and one sliding between cells (M8).
    @Test func animatedCursor() throws {
        for (name, shape) in [("block", ModeInfo.CursorShape.block), ("vertical", .vertical)] {
            var info = ModeInfo()
            info.cursorShape = shape
            info.cellPercentage = 25
            let m = Self.model([
                Self.line(0, "cursor here"),
                Self.line(2, "and over here"),
                .gridCursorGoto(grid: 1, row: 2, col: 5),
                .modeInfoSet(cursorStyleEnabled: true, modes: [info]),
                .modeChange(mode: "normal", index: 0),
            ])
            try Self.expectSame(m, size: Self.size(m), name: "cursor-fading-\(name)",
                                cursor: CursorDrawing(opacity: 0.4))
            try Self.expectSame(m, size: Self.size(m), name: "cursor-moving-\(name)",
                                cursor: CursorDrawing(opacity: 1, position: CGPoint(x: 3.5, y: 1.25)))
        }
    }

    @Test func syntheticBoldAndItalic() throws {
        let fonts = FontSet(name: "Monaco", size: 14)
        let ct = CoreTextRenderer(fonts: fonts)
        let mt = try #require(MetalRenderer(fonts: fonts))
        let m = Self.model([
            .hlAttrDefine(id: 1, attributes: Self.attrs { $0.bold = true }),
            .hlAttrDefine(id: 2, attributes: Self.attrs { $0.italic = true }),
            Self.line(0, "Monaco has no bold face", hl: 1),
            Self.line(1, "nor an italic one", hl: 2),
        ])
        let size = CGSize(width: fonts.cellSize.width * 40, height: fonts.cellSize.height * 8)
        try Self.expectSame(m, size: size, name: "synthetic", coreText: ct, metal: mt)
    }

    @Test func tallLinesAndDescenders() throws {
        let fonts = FontSet(name: "Menlo", size: 14, linespace: 6)
        let ct = CoreTextRenderer(fonts: fonts)
        let mt = try #require(MetalRenderer(fonts: fonts))
        let m = Self.model([
            .hlAttrDefine(id: 1, attributes: Self.attrs { $0.background = 0x313244 }),
            Self.line(0, "gjpqy │ ┃ █", hl: 1),
            Self.line(1, "gjpqy │ ┃ █"),
        ])
        let size = CGSize(width: fonts.cellSize.width * 40, height: fonts.cellSize.height * 8)
        try Self.expectSame(m, size: size, name: "tall", coreText: ct, metal: mt)
    }

    /// Each recording under fixtures/replay, at its last flush.
    @Test func recordedSessions() throws {
        let names = try FileManager.default.contentsOfDirectory(atPath: Self.fixtures.path).filter { $0.hasSuffix(".nvrec") }.sorted()
        #expect(!names.isEmpty)
        for name in names {
            var model = Model()
            var connection = 0
            let entries = try Recording.read(contentsOf: Self.fixtures.appendingPathComponent(name))
            for batch in try Replayer.redrawBatches(from: entries) {
                if batch.connection != connection {
                    connection = batch.connection
                    model = Model()
                }
                model.apply(batch.events)
            }
            try Self.expectSame(model, size: Self.size(model), name: String(name.dropLast(6)))
        }
    }

    /// A frame with more glyphs than one atlas holds still draws: the atlas
    /// starts over and the frame is drawn again.
    @Test func atlasStartsOverWhenFull() throws {
        let fonts = FontSet(name: "Menlo", size: 14)
        let mt = try #require(MetalRenderer(fonts: fonts))
        // Many sizes of the same text fill the atlas quickly through scaled
        // runs; simpler to draw several frames with all of CJK's common range.
        var events: [RedrawEvent] = []
        var scalar: UInt32 = 0x4E00
        for row in 0 ..< 40 {
            var cells: [GridLineCell] = []
            for _ in 0 ..< 60 {
                cells.append(GridLineCell(text: String(UnicodeScalar(scalar)!)))
                cells.append(GridLineCell(text: ""))
                scalar += 1
            }
            events.append(.gridLine(grid: 1, row: row, colStart: 0, cells: cells, wrap: false))
        }
        let m = Self.model(width: 120, height: 40, events)
        let image = try #require(mt.image(m, size: Self.size(m), scale: 2))
        #expect(image.width > 0)
    }
}
