import CoreGraphics
import CoreText
import Testing
@testable import NeoplexCore
@testable import NeoplexRender

/// FontSet (guifont, faces, metrics) and Shaper (cells → glyph runs).
struct FontTests {
    /// Created once: font creation goes through macOS's font server, which
    /// stalls under many parallel requests.
    nonisolated(unsafe) static let menlo = FontSet(name: "Menlo", size: 14)
    nonisolated(unsafe) static let menloShaper = Shaper(fonts: menlo)

    static let hasOxProto = FontSet.installedFont(named: "0xProto Nerd Font Mono", size: 14) != nil

    // MARK: FontSet

    @Test func findsFontsByFamilyPostScriptAndFullName() {
        for name in ["Menlo", "Menlo-Regular", "Menlo Regular", "menlo"] {
            let font = FontSet.installedFont(named: name, size: 12)
            #expect(font.map { CTFontCopyFamilyName($0) as String } == "Menlo", "\(name)")
        }
    }

    @Test func unknownFontsAreReportedNotSubstituted() {
        #expect(FontSet.installedFont(named: "No Such Font Anywhere", size: 12) == nil)
        let fonts = FontSet(guifont: GuiFont(parsing: "No_Such_Font:h15,Menlo"))
        #expect(fonts.missing == ["No Such Font"])
        // The next font in the list takes over, at the size the list asked for.
        #expect(CTFontCopyFamilyName(fonts.regular.font) as String == "Menlo")
        #expect(CTFontGetSize(fonts.regular.font) == 15)
    }

    @Test func nvimsDefaultGuifontResolvesToSFMono() {
        // nvim 0.13's default on macOS.
        let fonts = FontSet(guifont: GuiFont(parsing: "SF Mono,Menlo,Monaco,Courier New,monospace"))
        #expect(!fonts.noneFound)
        #expect(fonts.missing.isEmpty)
        let name = CTFontCopyPostScriptName(fonts.regular.font) as String
        #expect(name.contains("SFMono") || name.contains("Monospaced"), "got \(name)")
        #expect(CTFontGetSymbolicTraits(fonts.bold.font).contains(.traitBold))
    }

    @Test func onlyAListWithNoInstalledFontIsAnError() {
        #expect(!FontSet(guifont: GuiFont(parsing: "No_Such,Menlo")).noneFound)
        #expect(FontSet(guifont: GuiFont(parsing: "No_Such,Nor_This")).noneFound)
        #expect(!FontSet(guifont: GuiFont(parsing: "")).noneFound)
    }

    @Test func emptyGuifontUsesTheDefaultFontAndSize() {
        let fonts = FontSet(guifont: GuiFont(parsing: ""))
        #expect(fonts.missing.isEmpty)
        #expect(CTFontGetSize(fonts.regular.font) == FontSet.defaultSize)
    }

    @Test func biggerFontsMakeBiggerCells() {
        let small = FontSet(guifont: GuiFont(parsing: "Menlo:h12"))
        let big = FontSet(guifont: GuiFont(parsing: "Menlo:h20"))
        #expect(big.cellSize.width > small.cellSize.width)
        #expect(big.cellSize.height > small.cellSize.height)
    }

    @Test func linespaceAddsToTheCellHeightAndCentersTheText() {
        let plain = FontSet(name: "Menlo", size: 14)
        let spaced = FontSet(name: "Menlo", size: 14, linespace: 4)
        #expect(spaced.cellSize.height == plain.cellSize.height + 4)
        #expect(spaced.cellSize.width == plain.cellSize.width)
        #expect(spaced.baseline == plain.baseline + 2)
        // Negative values tighten rows, down to a point.
        #expect(FontSet(name: "Menlo", size: 14, linespace: -2).cellSize.height == plain.cellSize.height - 2)
        #expect(FontSet(name: "Menlo", size: 14, linespace: -500).cellSize.height == 1)
    }

    @Test func realFacesWhereTheFamilyHasThem() {
        let fonts = Self.menlo
        #expect(CTFontGetSymbolicTraits(fonts.bold.font).contains(.traitBold))
        #expect(CTFontGetSymbolicTraits(fonts.italic.font).contains(.traitItalic))
        #expect(fonts.bold.emboldenWidth == 0)
        #expect(CTFontGetMatrix(fonts.italic.font) == .identity)
    }

    @Test func syntheticFacesWhereItHasNone() {
        // Monaco ships a regular face only.
        let fonts = FontSet(name: "Monaco", size: 14)
        #expect(fonts.bold.emboldenWidth > 0)
        #expect(fonts.boldItalic.emboldenWidth > 0)
        #expect(fonts.regular.emboldenWidth == 0)
        #expect(CTFontGetMatrix(fonts.italic.font).c > 0, "italic isn't slanted")
        #expect(CTFontGetMatrix(fonts.regular.font) == .identity)
    }

    @Test func boldAndItalicOptionsApplyToTheRegularFace() {
        let fonts = FontSet(guifont: GuiFont(parsing: "Menlo:h14:b"))
        #expect(CTFontGetSymbolicTraits(fonts.regular.font).contains(.traitBold))
        #expect(CTFontGetSymbolicTraits(fonts.italic.font).contains([.traitBold, .traitItalic]))
    }

    @Test func laterGuifontEntriesAreFallbacks() {
        // Menlo has no glyph for "ア"; with Hiragino listed, that's the font used for it.
        let fonts = FontSet(guifont: GuiFont(parsing: "Menlo:h14,Hiragino_Sans"))
        let runs = Shaper(fonts: fonts).shape(["ア", ""], bold: false, italic: false)
        #expect(runs.map { CTFontCopyFamilyName($0.font) as String }.contains("Hiragino Sans"))
    }

    @Test func guifontOfTheFontInUse() {
        #expect(FontSet(guifont: GuiFont(parsing: "")).guifont.size == Double(FontSet.defaultSize))
        #expect(Self.menlo.guifont.optionValue == "Menlo:h14")
    }

    // MARK: Shaper

    @Test func eachGlyphSitsInItsCell() {
        let cell = Self.menlo.cellSize.width
        let runs = Self.menloShaper.shape(["a", "b", " ", "c"], bold: false, italic: false)
        let xs = runs.flatMap { run in run.positions.map { run.origin.x + $0.x } }
        #expect(xs.count == 4)
        for (i, x) in xs.enumerated() {
            #expect(abs(x - (CGFloat(i) * cell + Self.menlo.glyphInset)) < 0.01, "glyph \(i) at \(x)")
        }
    }

    @Test func blankCellsShapeToNothing() {
        #expect(Self.menloShaper.shape([" ", " ", ""], bold: false, italic: false).isEmpty)
    }

    @Test func standardLigaturesAreOn() {
        // Helvetica draws "fi" as one glyph, here spanning both cells.
        let runs = Shaper(fonts: FontSet(name: "Helvetica", size: 14)).shape(["f", "i"], bold: false, italic: false)
        #expect(runs.reduce(0) { $0 + $1.glyphs.count } == 1)
        #expect(runs.allSatisfy { $0.scale == 1 }, "a two-cell ligature was squeezed into one")
    }

    @Test(.enabled(if: FontTests.hasOxProto, "needs 0xProto Nerd Font Mono"))
    func spacesKeepContextualAlternatesApart() {
        let shaper = Shaper(fonts: FontSet(guifont: GuiFont(parsing: "0xProto_Nerd_Font_Mono:h14")))
        func glyphs(_ texts: [String]) -> [CGGlyph] { shaper.shape(texts, bold: false, italic: false).flatMap(\.glyphs) }
        let dash = glyphs(["-"])[0]
        #expect(glyphs(["-", ">"])[0] != dash, "-> isn't joined")
        // The old renderer dropped spaces before shaping, which joined these too.
        #expect(glyphs(["-", " ", ">"])[0] == dash)
    }

    @Test func wideGlyphInOneCellIsScaledToFit() {
        // nvim gives this emoji one cell when 'ambiwidth' or a plugin says so.
        let cell = Self.menlo.cellSize.width
        let runs = Self.menloShaper.shape(["☀\u{FE0F}", "x"], bold: false, italic: false)
        let emoji = runs.first { CTFontCopyFamilyName($0.font) as String == "Apple Color Emoji" }
        #expect(emoji != nil)
        if let emoji {
            #expect(emoji.scale < 1)
            #expect(emoji.origin.x >= 0 && emoji.origin.x < cell)
        }
        // "x" is still in the second cell.
        let x = runs.first { $0.scale == 1 }!
        #expect(abs(x.positions[0].x - (cell + Self.menlo.glyphInset)) < 0.01)
    }

    @Test func wideCharacterGetsBothCells() {
        let runs = Self.menloShaper.shape(["😀", "", "x"], bold: false, italic: false)
        let cell = Self.menlo.cellSize.width
        let x = runs.flatMap { run in run.positions.enumerated().map { (run, $0.element) } }.last!
        #expect(abs(x.0.origin.x + x.1.x - (2 * cell + Self.menlo.glyphInset)) < 0.01)
    }

    @Test func shapingIsCached() {
        let a = Self.menloShaper.shape(["q", "r"], bold: true, italic: false)
        let b = Self.menloShaper.shape(["q", "r"], bold: true, italic: false)
        #expect(a.map(\.glyphs) == b.map(\.glyphs))
        // Different faces don't share entries.
        let c = Self.menloShaper.shape(["q", "r"], bold: false, italic: false)
        #expect(a.map(\.glyphs) != c.map(\.glyphs) || a.first.map { CTFontCopyPostScriptName($0.font) } != c.first.map { CTFontCopyPostScriptName($0.font) })
    }
}
