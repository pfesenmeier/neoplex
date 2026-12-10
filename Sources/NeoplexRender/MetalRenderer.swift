import CoreGraphics
import CoreText
import Foundation
import Metal
import NeoplexCore
import QuartzCore

/// Draws the grid on the GPU: every frame is one instanced draw of quads,
/// in the same order the CoreText backend paints the same `Frame`.
///
/// Glyphs, box characters and underline patterns are rasterized once with
/// CoreGraphics into a `GlyphAtlas` at the display's pixel scale, with the
/// pen's position within its pixel baked in (in quarters), so text lands
/// where CoreText would put it. Backgrounds, cursors and straight lines are
/// solid quads.
///
/// Not thread-safe: use it from one thread (the main thread in the app).
public final class MetalRenderer: Renderer {
    public let fonts: FontSet
    public let shaper: Shaper
    public var cellSize: CGSize { fonts.cellSize }
    public var font: CTFont { fonts.regular.font }
    public var device: MTLDevice { gpu.device }
    public var backgroundAlpha: CGFloat = 1

    private let builder: FrameBuilder
    private let gpu: GPU
    private var atlas: GlyphAtlas?
    /// Instance buffers in flight, reused round-robin.
    private var buffers: [MTLBuffer?] = [nil, nil, nil]
    private var bufferIndex = 0
    private let inFlight = DispatchSemaphore(value: 3)
    private var instances: [Instance] = []

    /// A run's quads relative to its origin, so a run seen before costs one
    /// lookup instead of one per glyph. Keyed by the run, its color (which
    /// picks the smoothing) and where its origin falls within a pixel.
    private struct RunKey: Hashable {
        let id: Int
        let color: RGBColor
        let fx: UInt8
        let fy: UInt8
    }
    private struct GlyphQuad {
        /// The quad's top-left in pixels from the origin's whole pixel, y going down.
        var x: Int32
        var y: Int32
        var entry: GlyphAtlas.Entry
    }
    private var runCache: [RunKey: [GlyphQuad]] = [:]
    private static let runCacheLimit = 16384
    private let smoothingLevels = SmoothingLevels.shared

    /// Nil when there is no Metal device, or the shaders don't compile.
    public init?(fonts: FontSet) {
        guard let gpu = GPU.shared else { return nil }
        self.gpu = gpu
        self.fonts = fonts
        shaper = Shaper(fonts: fonts)
        builder = FrameBuilder(fonts: fonts, shaper: shaper)
    }

    public convenience init?(name: String? = nil, size: CGFloat = FontSet.defaultSize) {
        self.init(fonts: FontSet(name: name, size: size))
    }

    /// The CPU time of the last `render`, in milliseconds: building the
    /// frame, filling the atlas and encoding. Waiting for a drawable or for
    /// an earlier frame to finish isn't counted; that is `lastWaitTime`.
    public private(set) var lastCPUTime: Double = 0
    public private(set) var lastWaitTime: Double = 0

    /// Receives how long the GPU took for each finished frame, in
    /// milliseconds. Called on a Metal thread.
    public var onGPUTime: (@Sendable (Double) -> Void)?

    // MARK: Drawing

    /// Draws into the layer's next drawable and presents it. `size` is the
    /// layer's size in points; the drawable must already be `size × scale`.
    ///
    /// When the layer has `presentsWithTransaction` set, the drawable is
    /// presented with the current Core Animation transaction, which keeps it
    /// in step with a window that is being resized.
    ///
    /// `presented` gets the time the frame reached the screen, on
    /// `CACurrentMediaTime`'s clock, called on a Metal thread.
    public func render(_ snapshot: Model, size: CGSize, scale: CGFloat, cursor: CursorDrawing,
                       to layer: CAMetalLayer,
                       presented: (@Sendable (CFTimeInterval) -> Void)? = nil) {
        let start = DispatchTime.now().uptimeNanoseconds
        let frame = builder.frame(snapshot, size: size, cursor: cursor, backgroundAlpha: backgroundAlpha)
        let framed = DispatchTime.now().uptimeNanoseconds
        // Wait before `prepare`, which writes the instance buffer an earlier
        // frame may still be reading.
        inFlight.wait()
        let waited = DispatchTime.now().uptimeNanoseconds
        guard let instanceBuffer = prepare(frame, scale: scale) else {
            inFlight.signal()
            return
        }
        let built = DispatchTime.now().uptimeNanoseconds
        guard let drawable = layer.nextDrawable(), let commands = gpu.queue.makeCommandBuffer() else {
            inFlight.signal()
            return
        }
        let gotDrawable = DispatchTime.now().uptimeNanoseconds
        defer {
            let end = DispatchTime.now().uptimeNanoseconds
            lastCPUTime = Double((framed - start) + (built - waited) + (end - gotDrawable)) / 1_000_000
            lastWaitTime = Double((waited - framed) + (gotDrawable - built)) / 1_000_000
        }
        encode(frame, instanceBuffer: instanceBuffer, to: drawable.texture, commands: commands)
        let semaphore = inFlight
        let report = onGPUTime
        commands.addCompletedHandler { buffer in
            semaphore.signal()
            guard let report else { return }
            let ms = (buffer.gpuEndTime - buffer.gpuStartTime) * 1000
            report(ms)
        }
        if let presented {
            drawable.addPresentedHandler { drawable in
                if drawable.presentedTime > 0 { presented(drawable.presentedTime) }
            }
        }
        if layer.presentsWithTransaction {
            commands.commit()
            commands.waitUntilScheduled()
            drawable.present()
        } else {
            commands.present(drawable)
            commands.commit()
        }
    }

    /// Draws the frame offscreen at `scale` pixels per point and returns it
    /// as an image, for tests and image snapshots.
    public func image(_ snapshot: Model, size: CGSize, scale: CGFloat, cursor: CursorDrawing = .visible) -> CGImage? {
        let width = Int((size.width * scale).rounded(.up)), height = Int((size.height * scale).rounded(.up))
        let descriptor = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: .bgra8Unorm, width: width, height: height, mipmapped: false)
        descriptor.usage = [.renderTarget, .shaderRead]
        descriptor.storageMode = gpu.device.hasUnifiedMemory ? .shared : .managed
        let frame = builder.frame(snapshot, size: size, cursor: cursor, backgroundAlpha: backgroundAlpha)
        guard let target = gpu.device.makeTexture(descriptor: descriptor) else { return nil }
        inFlight.wait()
        defer { inFlight.signal() }
        guard let instanceBuffer = prepare(frame, scale: scale), let commands = gpu.queue.makeCommandBuffer() else { return nil }
        encode(frame, instanceBuffer: instanceBuffer, to: target, commands: commands)
        if target.storageMode == .managed, let blit = commands.makeBlitCommandEncoder() {
            blit.synchronize(resource: target)
            blit.endEncoding()
        }
        commands.commit()
        commands.waitUntilCompleted()

        var bytes = [UInt8](repeating: 0, count: width * height * 4)
        target.getBytes(&bytes, bytesPerRow: width * 4, from: MTLRegionMake2D(0, 0, width, height), mipmapLevel: 0)
        guard let provider = CGDataProvider(data: Data(bytes) as CFData) else { return nil }
        return CGImage(width: width, height: height, bitsPerComponent: 8, bitsPerPixel: 32, bytesPerRow: width * 4,
                       space: CGColorSpace(name: CGColorSpace.sRGB)!,
                       bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.noneSkipFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue),
                       provider: provider, decode: nil, shouldInterpolate: false, intent: .defaultIntent)
    }

    /// Draws through the GPU and copies the result into `context`, so the
    /// Metal backend can stand in wherever a CGContext is drawn into.
    public func draw(_ snapshot: Model, in context: CGContext, size: CGSize, cursor: CursorDrawing) {
        let scale = max(1, context.userSpaceToDeviceSpaceTransform.a.rounded())
        guard let image = image(snapshot, size: size, scale: scale, cursor: cursor) else { return }
        context.saveGState()
        context.interpolationQuality = .none
        context.draw(image, in: CGRect(origin: .zero, size: size))
        context.restoreGState()
    }

    /// Fills the next instance buffer from the frame. When the atlas fills
    /// up, starts a new one and tries again. Call only while holding a slot
    /// in `inFlight`.
    private func prepare(_ frame: Frame, scale: CGFloat) -> MTLBuffer? {
        if atlas?.scale != scale {
            atlas = GlyphAtlas(device: gpu.device, scale: scale, size: atlas?.size ?? GlyphAtlas.defaultSize)
            runCache.removeAll()
        }
        guard atlas != nil else { return nil }
        if runCache.count > Self.runCacheLimit { runCache.removeAll(keepingCapacity: true) }
        if !buildInstances(frame), var size = atlas?.size {
            // First an empty atlas of the same size, since the full one holds
            // glyphs from earlier frames. If this frame alone doesn't fit, a
            // bigger one, so the next frame doesn't start over again. A frame
            // that doesn't fit the largest draws what fits.
            while let fresh = GlyphAtlas(device: gpu.device, scale: scale, size: size) {
                atlas = fresh
                runCache.removeAll()
                if buildInstances(frame) || size >= GlyphAtlas.maxSize { break }
                size *= 2
            }
        }
        let length = max(1, instances.count) * MemoryLayout<Instance>.stride
        bufferIndex = (bufferIndex + 1) % buffers.count
        if (buffers[bufferIndex]?.length ?? 0) < length {
            // Grow with room to spare, so a busier frame doesn't reallocate.
            buffers[bufferIndex] = gpu.device.makeBuffer(length: length * 3 / 2, options: .storageModeShared)
        }
        guard let buffer = buffers[bufferIndex] else { return nil }
        // Safe to write: `inFlight` allows only as many frames as there are
        // buffers, and this one's last frame has finished before it is reused.
        instances.withUnsafeBytes { bytes in
            guard let base = bytes.baseAddress else { return }
            buffer.contents().copyMemory(from: base, byteCount: bytes.count)
        }
        return buffer
    }

    private func encode(_ frame: Frame, instanceBuffer: MTLBuffer, to target: MTLTexture, commands: MTLCommandBuffer) {
        let pass = MTLRenderPassDescriptor()
        pass.colorAttachments[0].texture = target
        pass.colorAttachments[0].loadAction = .clear
        pass.colorAttachments[0].storeAction = .store
        // Premultiplied, like everything else drawn into the target.
        let bg = Self.color(frame.background) * Float(frame.backgroundAlpha)
        pass.colorAttachments[0].clearColor = MTLClearColor(red: Double(bg.x), green: Double(bg.y), blue: Double(bg.z), alpha: Double(bg.w))
        guard let encoder = commands.makeRenderCommandEncoder(descriptor: pass), let atlas else { return }
        if !instances.isEmpty {
            encoder.setRenderPipelineState(gpu.pipeline)
            encoder.setVertexBuffer(instanceBuffer, offset: 0, index: 0)
            var viewport = SIMD2<Float>(Float(target.width), Float(target.height))
            encoder.setVertexBytes(&viewport, length: MemoryLayout<SIMD2<Float>>.size, index: 1)
            encoder.setFragmentTexture(atlas.texture, index: 0)
            encoder.drawPrimitives(type: .triangleStrip, vertexStart: 0, vertexCount: 4, instanceCount: instances.count)
        }
        encoder.endEncoding()
    }

    // MARK: Instances

    /// One quad. Matches `Instance` in the shader source.
    struct Instance {
        /// x, y, width, height in target pixels, y going down.
        var rect: SIMD4<Float>
        /// x, y, width, height in atlas pixels.
        var uv: SIMD4<Float> = .zero
        var color: SIMD4<Float>
        var kind: UInt32

        static let solid: UInt32 = 0
        static let tinted: UInt32 = 1
        static let colored: UInt32 = 2
    }

    /// Turns the frame's ops into quads. False when the atlas filled up.
    private func buildInstances(_ frame: Frame) -> Bool {
        guard let atlas else { return false }
        instances.removeAll(keepingCapacity: true)
        let scale = atlas.scale
        let height = frame.size.height
        var complete = true

        /// Pixel rect, y going down, from a rect in frame points.
        func pixels(_ r: CGRect) -> SIMD4<Float> {
            let x0 = (r.minX * scale).rounded(), x1 = (r.maxX * scale).rounded()
            let y0 = ((height - r.maxY) * scale).rounded(), y1 = ((height - r.minY) * scale).rounded()
            return SIMD4(Float(x0), Float(y0), Float(x1 - x0), Float(y1 - y0))
        }
        func add(_ entry: GlyphAtlas.Entry, penX: Int, penY: Int, color: SIMD4<Float>) {
            guard entry.width > 0 else { return }
            instances.append(Instance(
                rect: SIMD4(Float(penX + Int(entry.left)), Float(penY + Int(entry.top)), Float(entry.width), Float(entry.height)),
                uv: SIMD4(Float(entry.x), Float(entry.y), Float(entry.width), Float(entry.height)),
                color: color, kind: entry.isColor ? Instance.colored : Instance.tinted))
        }

        /// Adds one op's quads, at `alpha` opacity.
        func addOp(_ op: Frame.Op, alpha: Float) {
            switch op {
            case let .fill(rect, color):
                instances.append(Instance(rect: pixels(rect), color: Self.color(color, alpha: alpha), kind: Instance.solid))

            case let .glyphs(run, origin, color):
                let (ix, fx) = Self.quarters(origin.x * scale)
                let (iy, fy) = Self.quarters(origin.y * scale)
                let key = RunKey(id: run.id, color: color, fx: fx, fy: fy)
                let quads: [GlyphQuad]
                if let hit = runCache[key] {
                    quads = hit
                } else {
                    guard let made = runQuads(run, color: color, fx: fx, fy: fy, atlas: atlas) else {
                        complete = false
                        return
                    }
                    runCache[key] = made
                    quads = made
                }
                let c = Self.color(color, alpha: alpha)
                let penY = Int32((height * scale).rounded()) - Int32(iy)
                for q in quads {
                    let e = q.entry
                    instances.append(Instance(
                        rect: SIMD4(Float(Int32(ix) + q.x), Float(penY + q.y), Float(e.width), Float(e.height)),
                        uv: SIMD4(Float(e.x), Float(e.y), Float(e.width), Float(e.height)),
                        color: c, kind: e.isColor ? Instance.colored : Instance.tinted))
                }

            case let .box(text, cell, color):
                let thickness = fonts.lineThickness
                guard let entry = atlas.entry(.box(text), draw: {
                    Self.rasterBox(text, cell: cell.size, thickness: thickness, scale: scale)
                }) else { complete = false; return }
                let r = pixels(cell)
                add(entry, penX: Int(r.x), penY: Int(r.y), color: Self.color(color, alpha: alpha))

            case let .pattern(pattern, color):
                // Long underlines go in pieces a whole number of periods
                // long, so every piece starts at the same point of the pattern.
                let period: CGFloat
                switch pattern.style {
                case .dotted: period = 2 * pattern.thickness
                case .dashed: period = 5 * pattern.thickness
                case .curl: period = pattern.period
                }
                let piece = period * max(1, (256 / period).rounded(.down))
                let cellHeight = fonts.cellSize.height
                var x = pattern.x0
                while x < pattern.x1 {
                    let width = min(piece, pattern.x1 - x)
                    var key = pattern
                    key.x0 = 0
                    key.x1 = width
                    key.y = pattern.y - pattern.bottom
                    key.bottom = 0
                    guard let entry = atlas.entry(.pattern(key), draw: {
                        Self.rasterPattern(key, height: cellHeight, scale: scale)
                    }) else { complete = false; break }
                    let r = pixels(CGRect(x: x, y: pattern.bottom, width: width, height: cellHeight))
                    add(entry, penX: Int(r.x), penY: Int(r.y), color: Self.color(color, alpha: alpha))
                    x += width
                }

            case let .faded(inner, opacity):
                addOp(inner, alpha: alpha * Float(opacity))
            }
        }

        for op in frame.ops { addOp(op, alpha: 1) }
        return complete
    }

    /// The quads for a run whose origin is `fx`, `fy` quarters into its pixel.
    /// Nil when the atlas filled up.
    private func runQuads(_ run: GlyphRun, color: RGBColor, fx: UInt8, fy: UInt8, atlas: GlyphAtlas) -> [GlyphQuad]? {
        let scale = atlas.scale
        let isColor = CTFontGetSymbolicTraits(run.font).contains(.traitColorGlyphs)
        let smoothing = isColor ? 0 : smoothingLevels.level(for: color)
        let gray = smoothingLevels.grays[Int(smoothing)]
        var quads: [GlyphQuad] = []
        quads.reserveCapacity(run.glyphs.count)
        for (glyph, position) in zip(run.glyphs, run.positions) {
            // The pen in pixels from the origin's whole pixel, x right and y up.
            let px = CGFloat(fx) / 4 + (run.origin.x + position.x * run.scale) * scale
            let py = CGFloat(fy) / 4 + (run.origin.y + position.y * run.scale) * scale
            let (gx, gfx) = Self.quarters(px)
            let (gy, gfy) = Self.quarters(py)
            let key = GlyphAtlas.Key.glyph(font: run.font, glyph: glyph, scale: run.scale, embolden: run.emboldenWidth,
                                           fx: gfx, fy: gfy, smoothing: smoothing)
            guard let entry = atlas.entry(key, draw: {
                Self.rasterGlyph(glyph, font: run.font, scale: scale * run.scale, runScale: run.scale,
                                 embolden: run.emboldenWidth, fx: CGFloat(gfx) / 4, fy: CGFloat(gfy) / 4,
                                 gray: gray, isColor: isColor)
            }) else { return nil }
            guard entry.width > 0 else { continue }
            quads.append(GlyphQuad(x: Int32(gx) + Int32(entry.left), y: -Int32(gy) + Int32(entry.top), entry: entry))
        }
        return quads
    }

    /// Splits a pixel coordinate into a whole pixel and quarters of one.
    private static func quarters(_ v: CGFloat) -> (Int, UInt8) {
        var whole = v.rounded(.down)
        var q = ((v - whole) * 4).rounded()
        if q == 4 {
            whole += 1
            q = 0
        }
        return (Int(whole), UInt8(q))
    }

    static func color(_ rgb: RGBColor, alpha: Float = 1) -> SIMD4<Float> {
        SIMD4(Float((rgb >> 16) & 0xFF) / 255, Float((rgb >> 8) & 0xFF) / 255, Float(rgb & 0xFF) / 255, alpha)
    }

    // MARK: Rasterizing

    /// One glyph at `scale` pixels per point, with the pen `fx`, `fy` pixels
    /// into its pixel. Drawn as the CoreText backend draws it.
    /// `gray` sets how much CoreGraphics thickens it (see `SmoothingLevels`);
    /// the result is still stored as white.
    private static func rasterGlyph(_ glyph: CGGlyph, font: CTFont, scale: CGFloat, runScale: CGFloat, embolden: CGFloat,
                                    fx: CGFloat, fy: CGFloat, gray: CGFloat, isColor: Bool) -> Raster? {
        var g = glyph
        var bounds = CGRect.zero
        CTFontGetBoundingRectsForGlyphs(font, .horizontal, &g, &bounds, 1)
        guard !bounds.isEmpty else { return nil }
        // A slanted (synthetic italic) font leans past its upright bounds.
        let matrix = CTFontGetMatrix(font)
        let lean = abs(matrix.c) * max(abs(bounds.minY), abs(bounds.maxY))
        bounds = bounds.insetBy(dx: -lean, dy: 0)
        let margin = 2 + (embolden / runScale) * scale
        let minX = (bounds.minX * scale - margin).rounded(.down)
        let maxX = (bounds.maxX * scale + margin).rounded(.up) + 1
        let minY = (bounds.minY * scale - margin).rounded(.down)
        let maxY = (bounds.maxY * scale + margin).rounded(.up) + 1
        let raster = Raster.draw(width: Int(maxX - minX), height: Int(maxY - minY), left: Int(minX), top: -Int(maxY), isColor: isColor) { context in
            context.setFillColor(gray: gray, alpha: 1)
            context.setStrokeColor(gray: gray, alpha: 1)
            context.translateBy(x: -minX + fx, y: -minY + fy)
            context.scaleBy(x: scale, y: scale)
            if embolden > 0 {
                context.setTextDrawingMode(.fillStroke)
                context.setLineWidth(embolden / runScale)
            }
            var position = CGPoint.zero
            CTFontDrawGlyphs(font, &g, &position, 1, context)
        }
        guard !isColor, var raster else { return raster }
        // Back to white: the shader tints by alpha.
        for i in stride(from: 0, to: raster.bytes.count, by: 4) {
            let a = raster.bytes[i + 3]
            raster.bytes[i] = a
            raster.bytes[i + 1] = a
            raster.bytes[i + 2] = a
        }
        return raster
    }

    private static func rasterBox(_ text: String, cell: CGSize, thickness: CGFloat, scale: CGFloat) -> Raster? {
        let width = Int((cell.width * scale).rounded()), height = Int((cell.height * scale).rounded())
        return Raster.draw(width: width, height: height, left: 0, top: 0) { context in
            context.scaleBy(x: scale, y: scale)
            context.translateBy(x: 0, y: cell.height)
            context.scaleBy(x: 1, y: -1)
            BoxDrawing.draw(text, cell: cell, thickness: thickness, in: context)
        }
    }

    /// A pattern piece starting at x 0 in a strip one cell tall.
    private static func rasterPattern(_ pattern: Frame.Pattern, height: CGFloat, scale: CGFloat) -> Raster? {
        let width = Int((pattern.x1 * scale).rounded()), pixelHeight = Int((height * scale).rounded())
        return Raster.draw(width: width, height: pixelHeight, left: 0, top: 0) { context in
            context.scaleBy(x: scale, y: scale)
            pattern.stroke(in: context)
        }
    }
}

// MARK: - Shared GPU state

/// The device, queue and pipeline, made once and shared by every renderer.
private final class GPU: @unchecked Sendable {
    let device: MTLDevice
    let queue: MTLCommandQueue
    let pipeline: MTLRenderPipelineState

    static let shared: GPU? = {
        do {
            return try GPU()
        } catch {
            FileHandle.standardError.write(Data("Metal is unavailable: \(error)\n".utf8))
            return nil
        }
    }()

    private struct Unavailable: Error, CustomStringConvertible {
        var description: String
    }

    private init() throws {
        guard let device = MTLCreateSystemDefaultDevice() else { throw Unavailable(description: "no Metal device") }
        guard let queue = device.makeCommandQueue() else { throw Unavailable(description: "no command queue") }
        // Compiled from source at startup, because the Command Line Tools
        // have no offline Metal compiler. It takes a few milliseconds.
        let library = try device.makeLibrary(source: Self.source, options: nil)
        let descriptor = MTLRenderPipelineDescriptor()
        descriptor.label = "Grid"
        descriptor.vertexFunction = library.makeFunction(name: "gridVertex")
        descriptor.fragmentFunction = library.makeFunction(name: "gridFragment")
        let color = descriptor.colorAttachments[0]!
        color.pixelFormat = .bgra8Unorm
        // Premultiplied "over", the same blend CoreGraphics does.
        color.isBlendingEnabled = true
        color.sourceRGBBlendFactor = .one
        color.sourceAlphaBlendFactor = .one
        color.destinationRGBBlendFactor = .oneMinusSourceAlpha
        color.destinationAlphaBlendFactor = .oneMinusSourceAlpha
        self.device = device
        self.queue = queue
        pipeline = try device.makeRenderPipelineState(descriptor: descriptor)
    }

    /// Quads drawn as instances of a four-vertex strip. Colors are blended
    /// as stored (sRGB values, no linear conversion), as CoreGraphics does
    /// in an sRGB bitmap.
    static let source = """
        #include <metal_stdlib>
        using namespace metal;

        struct Instance {
            float4 rect;
            float4 uv;
            float4 color;
            uint kind;
        };

        struct Varyings {
            float4 position [[position]];
            float2 uv;
            float4 color;
            uint kind [[flat]];
        };

        vertex Varyings gridVertex(uint vid [[vertex_id]], uint iid [[instance_id]],
                                   device const Instance *instances [[buffer(0)]],
                                   constant float2 &viewport [[buffer(1)]]) {
            Instance quad = instances[iid];
            float2 corner = float2(vid & 1, vid >> 1);
            float2 p = quad.rect.xy + corner * quad.rect.zw;
            Varyings out;
            out.position = float4(p.x / viewport.x * 2 - 1, 1 - p.y / viewport.y * 2, 0, 1);
            out.uv = quad.uv.xy + corner * quad.uv.zw;
            out.color = quad.color;
            out.kind = quad.kind;
            return out;
        }

        fragment float4 gridFragment(Varyings in [[stage_in]], texture2d<float> atlas [[texture(0)]]) {
            // Premultiplied output; color.a is the op's opacity, 1 unless faded.
            float a = in.color.a;
            if (in.kind == 0) {
                return float4(in.color.rgb * a, a);
            }
            float4 texel = atlas.read(uint2(in.uv));
            if (in.kind == 2) {
                return texel * a;
            }
            return float4(in.color.rgb * texel.a * a, texel.a * a);
        }
        """
}
