import AppKit
import CoreGraphics
import CoreText
import Foundation
import NeoplexCore

/// One style of the grid font: the CoreText font to shape with, and how to
/// fake a bold the family doesn't have.
public struct FontFace: @unchecked Sendable {
    public let font: CTFont
    /// Stroke width to thicken glyphs by, or 0 when the font is a real bold
    /// (or no bold was asked for).
    public let emboldenWidth: CGFloat
}

/// The four faces of the grid font, with the cell metrics they share.
///
/// Built from `guifont` and `linespace`. The first font in `guifont` that
/// exists is the main font; the others become its fallback list, ahead of
/// the system's own. The cell size comes from the main font alone.
public struct FontSet: @unchecked Sendable {
    public let regular: FontFace
    public let bold: FontFace
    public let italic: FontFace
    public let boldItalic: FontFace

    /// The size of one grid cell in whole points.
    public let cellSize: CGSize
    /// Distance from the top of a cell down to the baseline.
    public let baseline: CGFloat
    /// Shifts each glyph so the font's own advance sits centered in the
    /// rounded cell, instead of hanging over its right edge.
    public let glyphInset: CGFloat
    public let underlinePosition: CGFloat
    public let lineThickness: CGFloat
    public let strikePosition: CGFloat

    /// Names in `guifont` that matched no installed font.
    public let missing: [String]
    /// True when `guifont` names fonts but none of them exist, so the
    /// default font is used. Missing names further down the list are
    /// normal (nvim's own default lists fonts from several systems).
    public var noneFound: Bool { found == 0 && !missing.isEmpty }
    private let found: Int

    /// The size used when `guifont` gives none.
    public static let defaultSize: CGFloat = 15

    /// The fonts `guifont` names, or the user's fixed-pitch font (Settings ›
    /// Fonts) when it names none that exist.
    public init(guifont: GuiFont, linespace: Int = 0) {
        let size = guifont.size.map { CGFloat($0) } ?? Self.defaultSize
        var missing: [String] = []
        var found: [(GuiFont.Entry, CTFont)] = []
        for entry in guifont.entries {
            let entrySize = entry.size.map { CGFloat($0) } ?? size
            if let font = Self.font(named: entry.name, size: entrySize) {
                found.append((entry, font))
            } else {
                missing.append(entry.name)
            }
        }

        let main = found.first?.1 ?? Self.defaultFont(size: size)
        let mainEntry = found.first?.0
        // The rest go in front of the system's cascade list.
        let cascade = found.dropFirst().map { CTFontCopyFontDescriptor($0.1) }
        self.init(base: main, cascade: cascade, wantBold: mainEntry?.bold ?? false, wantItalic: mainEntry?.italic ?? false,
                  linespace: linespace, missing: missing, found: found.count)
    }

    /// A single named font, for tests and as a fallback.
    public init(name: String? = nil, size: CGFloat = FontSet.defaultSize, linespace: Int = 0) {
        let font = name.flatMap { Self.font(named: $0, size: size) } ?? Self.defaultFont(size: size)
        self.init(base: font, cascade: [], wantBold: false, wantItalic: false, linespace: linespace, missing: [], found: 1)
    }

    /// `wantBold` and `wantItalic` are `:b` and `:i` on the main font: the
    /// regular face is then bold or italic too.
    private init(base: CTFont, cascade: [CTFontDescriptor], wantBold: Bool, wantItalic: Bool, linespace: Int,
                 missing: [String], found: Int) {
        self.missing = missing
        self.found = found
        regular = Self.face(base, bold: wantBold, italic: wantItalic, cascade: cascade)
        bold = Self.face(base, bold: true, italic: wantItalic, cascade: cascade)
        italic = Self.face(base, bold: wantBold, italic: true, cascade: cascade)
        boldItalic = Self.face(base, bold: true, italic: true, cascade: cascade)

        let font = base
        var glyph = CGGlyph(0)
        var m: UniChar = 0x4D // "M"
        CTFontGetGlyphsForCharacters(font, &m, &glyph, 1)
        var advance = CGSize.zero
        CTFontGetAdvancesForGlyphs(font, .horizontal, &glyph, &advance, 1)

        let ascent = CTFontGetAscent(font)
        let descent = CTFontGetDescent(font)
        let leading = CTFontGetLeading(font)
        let lineHeight = (ascent + descent + leading).rounded(.up)
        // linespace is extra room split above and below the text, as in other
        // GUIs. A negative value tightens rows, but never below one point.
        let height = max(1, lineHeight + CGFloat(linespace))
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

    public func face(bold isBold: Bool, italic isItalic: Bool) -> FontFace {
        switch (isBold, isItalic) {
        case (true, true): return boldItalic
        case (true, false): return bold
        case (false, true): return italic
        case (false, false): return regular
        }
    }

    /// The family's real face where it has one. Otherwise italic is a
    /// slanted copy, and bold is drawn with a stroke around each glyph.
    private static func face(_ base: CTFont, bold: Bool, italic: Bool, cascade: [CTFontDescriptor]) -> FontFace {
        let face = face(base, bold: bold, italic: italic)
        guard !cascade.isEmpty else { return face }
        let attributes = CTFontDescriptorCreateWithAttributes([kCTFontCascadeListAttribute: cascade] as CFDictionary)
        // Pass the matrix along, so a slanted face stays slanted.
        var matrix = CTFontGetMatrix(face.font)
        return FontFace(font: CTFontCreateCopyWithAttributes(face.font, 0, &matrix, attributes), emboldenWidth: face.emboldenWidth)
    }

    private static func face(_ base: CTFont, bold: Bool, italic: Bool) -> FontFace {
        var traits: CTFontSymbolicTraits = []
        if bold { traits.insert(.traitBold) }
        if italic { traits.insert(.traitItalic) }
        if traits.isEmpty { return FontFace(font: base, emboldenWidth: 0) }

        if let real = CTFontCreateCopyWithSymbolicTraits(base, 0, nil, traits, traits) {
            return FontFace(font: real, emboldenWidth: 0)
        }
        // Take whatever real face there is (bold without italic, say) and fake the rest.
        var font = base
        var have: CTFontSymbolicTraits = []
        for t in [CTFontSymbolicTraits.traitBold, .traitItalic] where traits.contains(t) {
            if let real = CTFontCreateCopyWithSymbolicTraits(font, 0, nil, have.union(t), have.union(t)) {
                font = real
                have.insert(t)
            }
        }
        if italic, !have.contains(.traitItalic) {
            // About 12°, the slant of most real italics.
            var skew = CGAffineTransform(a: 1, b: 0, c: 0.21, d: 1, tx: 0, ty: 0)
            font = CTFontCreateCopyWithAttributes(font, 0, &skew, nil)
        }
        let embolden = bold && !have.contains(.traitBold) ? max(0.5, CTFontGetSize(base) / 24) : 0
        return FontFace(font: font, emboldenWidth: embolden)
    }

    /// An installed font by name, or one of the names that mean the system's
    /// monospaced font: "SF Mono" (which macOS has but doesn't list under
    /// that name) and the generic "monospace".
    static func font(named name: String, size: CGFloat) -> CTFont? {
        if let font = installedFont(named: name, size: size) { return font }
        switch name.lowercased() {
        case "sf mono", "monospace", "ui-monospace":
            return NSFont.monospacedSystemFont(ofSize: size, weight: .regular) as CTFont
        default:
            return nil
        }
    }

    /// The installed font with this PostScript, full or family name, or nil.
    /// CoreText never fails to make a font from a name: it quietly
    /// substitutes another, so check the result is the one asked for.
    static func installedFont(named name: String, size: CGFloat) -> CTFont? {
        let byName = CTFontCreateWithName(name as CFString, size, nil)
        let names = [kCTFontPostScriptNameKey, kCTFontFullNameKey, kCTFontFamilyNameKey]
            .compactMap { CTFontCopyName(byName, $0) as String? }
        if names.contains(where: { $0.caseInsensitiveCompare(name) == .orderedSame }) { return byName }

        // A family name, which CTFontCreateWithName doesn't always resolve.
        let descriptor = CTFontDescriptorCreateWithAttributes([kCTFontFamilyNameAttribute: name] as CFDictionary)
        guard let match = CTFontDescriptorCreateMatchingFontDescriptor(descriptor, nil) else { return nil }
        let family = CTFontDescriptorCopyAttribute(match, kCTFontFamilyNameAttribute) as? String
        guard family?.caseInsensitiveCompare(name) == .orderedSame else { return nil }
        return CTFontCreateWithFontDescriptor(match, size, nil)
    }

    static func defaultFont(size: CGFloat) -> CTFont {
        CTFontCreateUIFontForLanguage(.userFixedPitch, size, nil)
            ?? CTFontCreateWithName("Menlo" as CFString, size, nil)
    }

    /// The `guifont` that names the main font as it is, for building a new
    /// value (a size change) when `guifont` itself is empty.
    public var guifont: GuiFont {
        let family = CTFontCopyFamilyName(regular.font) as String
        return GuiFont(entries: [GuiFont.Entry(name: family, size: Double(CTFontGetSize(regular.font)))])
    }
}
