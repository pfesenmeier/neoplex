import CoreGraphics
import CoreText
import Metal

/// A texture holding every glyph, box character and underline pattern drawn
/// so far, each rasterized once at the display's pixel scale.
///
/// Entries are packed in shelves: rows of the texture filled left to
/// right. Nothing is ever removed one by one. When the texture is full the
/// renderer starts a new, empty atlas and draws the frame again, in a
/// bigger texture when one frame needs more room than the atlas has.
///
/// Every entry is white with coverage in alpha (premultiplied), except
/// color glyphs (emoji), which keep their own colors. The shader tints the
/// white ones.
final class GlyphAtlas {
    enum Key: Hashable {
        /// `fx` and `fy` are the pen's position within its pixel, in
        /// quarters. `smoothing` is the step from `SmoothingLevels`.
        case glyph(font: CTFont, glyph: CGGlyph, scale: CGFloat, embolden: CGFloat, fx: UInt8, fy: UInt8, smoothing: UInt8)
        case box(String)
        /// A piece of a dotted, dashed or curly underline, with `x0` and
        /// `bottom` moved to 0.
        case pattern(Frame.Pattern)
    }

    struct Entry {
        /// Where the entry is in the texture, in pixels. Empty for a glyph with no ink.
        var x: UInt16, y: UInt16, width: UInt16, height: UInt16
        /// The entry's top-left relative to the pen, in pixels, y going down.
        var left: Int16, top: Int16
        /// True for color glyphs, which are drawn as they are, not tinted.
        var isColor: Bool

        static let empty = Entry(x: 0, y: 0, width: 0, height: 0, left: 0, top: 0, isColor: false)
    }

    let texture: MTLTexture
    let size: Int
    /// Device pixels per point.
    let scale: CGFloat
    private var entries: [Key: Entry] = [:]
    private var shelfX = 0
    private var shelfY = 0
    private var shelfHeight = 0
    /// Room around each entry, so neighbors never bleed into each other.
    private static let gap = 1
    static let defaultSize = 2048
    /// 64 MB. Larger is more memory than a frame of text should ever need.
    static let maxSize = 4096

    init?(device: MTLDevice, scale: CGFloat, size: Int = defaultSize) {
        let descriptor = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: .bgra8Unorm, width: size, height: size, mipmapped: false)
        descriptor.usage = .shaderRead
        descriptor.storageMode = device.hasUnifiedMemory ? .shared : .managed
        guard let texture = device.makeTexture(descriptor: descriptor) else { return nil }
        texture.label = "Glyph atlas"
        self.texture = texture
        self.size = size
        self.scale = scale
    }

    var count: Int { entries.count }

    /// The entry for `key`, drawing it with `draw` the first time. `draw`
    /// returns the bitmap and where its top-left sits relative to the pen,
    /// or nil when there is nothing to draw. Returns nil when the atlas is full.
    /// An entry too big for any atlas of this size is left out (drawn as empty),
    /// so it can't make every frame start a new atlas.
    func entry(_ key: Key, draw: () -> Raster?) -> Entry? {
        if let hit = entries[key] { return hit }
        guard let raster = draw(), raster.width + Self.gap <= size, raster.height + Self.gap <= size else {
            entries[key] = .empty
            return .empty
        }
        guard let (x, y) = place(width: raster.width, height: raster.height) else { return nil }
        raster.bytes.withUnsafeBytes { bytes in
            texture.replace(region: MTLRegionMake2D(x, y, raster.width, raster.height), mipmapLevel: 0,
                            withBytes: bytes.baseAddress!, bytesPerRow: raster.width * 4)
        }
        let entry = Entry(x: UInt16(x), y: UInt16(y), width: UInt16(raster.width), height: UInt16(raster.height),
                          left: Int16(raster.left), top: Int16(raster.top), isColor: raster.isColor)
        entries[key] = entry
        return entry
    }

    private func place(width: Int, height: Int) -> (Int, Int)? {
        guard width + Self.gap <= size, height + Self.gap <= size else { return nil }
        if shelfX + width + Self.gap > size {
            shelfY += shelfHeight
            shelfX = 0
            shelfHeight = 0
        }
        guard shelfY + height + Self.gap <= size else { return nil }
        defer {
            shelfX += width + Self.gap
            shelfHeight = max(shelfHeight, height + Self.gap)
        }
        return (shelfX, shelfY)
    }
}

/// A bitmap to put in the atlas: BGRA, premultiplied, top row first.
struct Raster {
    var width: Int
    var height: Int
    var bytes: [UInt8]
    /// The bitmap's top-left relative to the pen, in pixels, y going down.
    var left: Int
    var top: Int
    var isColor = false

    /// Draws into a fresh transparent bitmap with white fill and stroke.
    /// `body` gets a context with its origin at the bitmap's bottom-left,
    /// in pixels, y going up.
    static func draw(width: Int, height: Int, left: Int, top: Int, isColor: Bool = false,
                     _ body: (CGContext) -> Void) -> Raster? {
        guard width > 0, height > 0 else { return nil }
        var bytes = [UInt8](repeating: 0, count: width * height * 4)
        let drawn = bytes.withUnsafeMutableBytes { buffer -> Bool in
            guard let context = CGContext(
                data: buffer.baseAddress, width: width, height: height, bitsPerComponent: 8, bytesPerRow: width * 4,
                space: CGColorSpace(name: CGColorSpace.sRGB)!,
                bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue)
            else { return false }
            context.setFillColor(gray: 1, alpha: 1)
            context.setStrokeColor(gray: 1, alpha: 1)
            body(context)
            return true
        }
        guard drawn else { return nil }
        return Raster(width: width, height: height, bytes: bytes, left: left, top: top, isColor: isColor)
    }
}
