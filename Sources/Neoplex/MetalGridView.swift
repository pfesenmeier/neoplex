import AppKit
import Metal
import NeoplexRender
import QuartzCore

/// The layer the Metal backend draws into: a CAMetalLayer covering the grid
/// view, under the marked-text overlay. It takes no mouse events; the grid
/// view behind it handles them.
@MainActor
final class MetalGridView: NSView {
    let metalLayer = CAMetalLayer()

    init(device: MTLDevice) {
        super.init(frame: .zero)
        metalLayer.device = device
        metalLayer.pixelFormat = .bgra8Unorm
        // The renderer blends sRGB values as CoreGraphics does, so tag the
        // output sRGB and let the system convert it for the display.
        metalLayer.colorspace = CGColorSpace(name: CGColorSpace.sRGB)
        metalLayer.framebufferOnly = true
        metalLayer.isOpaque = true
        // Two drawables, not three: one less frame queued between a redraw and the screen.
        metalLayer.maximumDrawableCount = 2
        wantsLayer = true
        // Until the next frame, keep the last one pinned top-left, unscaled,
        // as the CoreText view does during a live resize.
        layerContentsPlacement = .topLeft
        layerContentsRedrawPolicy = .never
        autoresizingMask = [.width, .height]
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("not used") }

    override func makeBackingLayer() -> CALayer { metalLayer }
    override var isOpaque: Bool { metalLayer.isOpaque }
    override func hitTest(_ point: NSPoint) -> NSView? { nil }

    /// Device pixels per point on the window's screen.
    var scale: CGFloat { window?.backingScaleFactor ?? NSScreen.main?.backingScaleFactor ?? 2 }

    /// Matches the drawable to the view's size in pixels.
    func updateDrawableSize() {
        metalLayer.contentsScale = scale
        let size = CGSize(width: (bounds.width * scale).rounded(), height: (bounds.height * scale).rounded())
        if size.width > 0, size.height > 0, metalLayer.drawableSize != size { metalLayer.drawableSize = size }
    }

    override func setFrameSize(_ newSize: NSSize) {
        super.setFrameSize(newSize)
        updateDrawableSize()
    }

    override func viewDidChangeBackingProperties() {
        super.viewDidChangeBackingProperties()
        updateDrawableSize()
    }
}

/// Draws the input method's marked text above whichever backend draws the grid.
@MainActor
final class MarkedTextView: NSView {
    weak var grid: GridView?

    override init(frame: NSRect) {
        super.init(frame: frame)
        autoresizingMask = [.width, .height]
        isHidden = true
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("not used") }

    override var isOpaque: Bool { false }
    override func hitTest(_ point: NSPoint) -> NSView? { nil }

    override func draw(_ dirtyRect: NSRect) {
        guard let grid, let snapshot = grid.currentSnapshot, let context = NSGraphicsContext.current?.cgContext else { return }
        grid.drawMarkedText(snapshot, in: context)
    }
}
