import CoreGraphics
import CoreText
import Foundation
import NeoplexCore

/// The text thickening ("font smoothing") CoreGraphics applies for a given
/// text color.
///
/// CoreGraphics draws light text bolder than dark text, in a few discrete
/// steps chosen from the fill color alone (five with smoothing on; one when
/// the user has turned font smoothing off). The atlas draws each glyph in
/// a gray with the same step as the text color, so Metal text has the same
/// weight as CoreText text.
///
/// The steps aren't documented, so they are found by drawing: a probe glyph
/// in every gray, keeping one gray per distinct result. A color's step is
/// the gray whose probe matches its own.
final class SmoothingLevels: @unchecked Sendable {
    static let shared = SmoothingLevels()

    /// One gray per step, darkest first.
    let grays: [CGFloat]
    private let probes: [[UInt8]]
    private let lock = NSLock()
    private var cache: [RGBColor: UInt8] = [:]

    /// CTFont is immutable.
    nonisolated(unsafe) private static let font = CTFontCreateWithName("Menlo" as CFString, 14, nil)
    private static let size = 16

    init() {
        var grays: [CGFloat] = []
        var probes: [[UInt8]] = []
        for v in 0 ... 255 {
            let gray = CGFloat(v) / 255
            let probe = Self.probe(red: gray, green: gray, blue: gray)
            if probe != probes.last {
                grays.append(gray)
                probes.append(probe)
            }
        }
        self.grays = grays
        self.probes = probes
    }

    /// The step for text drawn in `color`, an index into `grays`.
    func level(for color: RGBColor) -> UInt8 {
        if grays.count == 1 { return 0 }
        if let hit = lock.withLock({ cache[color] }) { return hit }
        let probe = Self.probe(red: CGFloat((color >> 16) & 0xFF) / 255, green: CGFloat((color >> 8) & 0xFF) / 255,
                               blue: CGFloat(color & 0xFF) / 255)
        // An exact match is expected; the nearest is a fallback.
        var best = 0, bestDistance = Int.max
        for (i, p) in probes.enumerated() {
            let distance = zip(p, probe).reduce(0) { $0 + abs(Int($1.0) - Int($1.1)) }
            if distance < bestDistance {
                best = i
                bestDistance = distance
            }
        }
        lock.withLock { cache[color] = UInt8(best) }
        return UInt8(best)
    }

    /// The alpha of a probe glyph drawn in this color, which is all smoothing changes.
    private static func probe(red: CGFloat, green: CGFloat, blue: CGFloat) -> [UInt8] {
        let n = size
        var bytes = [UInt8](repeating: 0, count: n * n * 4)
        bytes.withUnsafeMutableBytes { buffer in
            guard let context = CGContext(
                data: buffer.baseAddress, width: n, height: n, bitsPerComponent: 8, bytesPerRow: n * 4,
                space: CGColorSpace(name: CGColorSpace.sRGB)!,
                bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue)
            else { return }
            context.setFillColor(red: red, green: green, blue: blue, alpha: 1)
            var glyph = CGGlyph(0)
            var character: UniChar = 0x61 // "a"
            CTFontGetGlyphsForCharacters(font, &character, &glyph, 1)
            var position = CGPoint(x: 3.3, y: 4)
            CTFontDrawGlyphs(font, &glyph, &position, 1, context)
        }
        return stride(from: 3, to: bytes.count, by: 4).map { bytes[$0] }
    }
}
