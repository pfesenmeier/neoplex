import AppKit
import NeoplexCore
import NeoplexRender

/// The window's content: a frame around one card, the card holding a header
/// and the grid, in the spirit of a Rex window with one pane
/// (docs/design/rex.md). Sizes are Rex's, in points.
///
/// There is no titlebar. The traffic lights sit in the card's header, next
/// to the title, and the frame and header drag the window.
///
/// Per-pane chrome (one card per nvim window, gaps, focus highlights) is
/// M9c; until multigrid there is one card for the whole grid.
@MainActor
final class ChromeView: NSView {
    /// Space between the window's edge and the card.
    static let margin: CGFloat = 8
    /// The header along the top of the card.
    static let headerHeight: CGFloat = 36
    /// Minimum space between the card's edge and the grid, left and right,
    /// and below. Leftover pixels from whole cells add to it.
    static let paddingX: CGFloat = 10
    static let paddingY: CGFloat = 6
    static let cornerRadius: CGFloat = 11
    /// Where the traffic lights go, from the window's top-left: the first
    /// button's left edge, and the buttons' vertical center.
    static let trafficLightX: CGFloat = 17
    static let trafficLightCenterY: CGFloat = 25
    /// Where the title starts, after the traffic lights.
    static let titleX: CGFloat = 92

    /// Space around the grid on each side, from the window's content edge.
    static var insets: NSEdgeInsets {
        NSEdgeInsets(top: margin + headerHeight, left: margin + paddingX, bottom: margin + paddingY, right: margin + paddingX)
    }

    /// The content size that fits a grid of `gridSize` points.
    static func contentSize(forGrid gridSize: NSSize) -> NSSize {
        NSSize(width: gridSize.width + insets.left + insets.right, height: gridSize.height + insets.top + insets.bottom)
    }

    let gridView: GridView
    private let card = CardView()
    private let titleLabel = NSTextField(labelWithString: "")
    private var blurView: NSVisualEffectView?
    private var palette = ChromePalette(background: 0, darkAppearance: true, style: .glass, tinted: true)
    /// How opaque the frame and card are drawn, below 1 for a translucent window.
    private var opacity: CGFloat = 1

    init(gridView: GridView) {
        self.gridView = gridView
        super.init(frame: .zero)
        wantsLayer = true
        addSubview(card)
        titleLabel.font = .systemFont(ofSize: 13, weight: .medium)
        titleLabel.lineBreakMode = .byTruncatingTail
        titleLabel.cell?.truncatesLastVisibleLine = true
        card.addSubview(titleLabel)
        gridView.autoresizingMask = []
        card.addSubview(gridView)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("not used") }

    override var isFlipped: Bool { true }
    override var mouseDownCanMoveWindow: Bool { true }

    /// Called when the system appearance changes, which an untinted chrome follows.
    var onAppearanceChange: (() -> Void)?

    override func viewDidChangeEffectiveAppearance() {
        super.viewDidChangeEffectiveAppearance()
        onAppearanceChange?()
    }

    var title: String {
        get { titleLabel.stringValue }
        set { titleLabel.stringValue = newValue }
    }

    /// Recolors the chrome. `opacity` below 1 makes the frame and card
    /// translucent; `blur` then blurs what shows through.
    func apply(_ palette: ChromePalette, opacity: CGFloat, blur: Bool) {
        self.palette = palette
        self.opacity = opacity
        if opacity < 1, blur {
            if blurView == nil {
                let view = NSVisualEffectView()
                view.blendingMode = .behindWindow
                view.material = .underWindowBackground
                view.state = .active
                addSubview(view, positioned: .below, relativeTo: card)
                blurView = view
            }
        } else {
            blurView?.removeFromSuperview()
            blurView = nil
        }
        card.apply(palette, opacity: opacity)
        updateTitleColor()
        layoutChrome()
        needsDisplay = true
    }

    /// Dims the title while the window isn't key, as AppKit does.
    func windowKeyChanged() { updateTitleColor() }

    private func updateTitleColor() {
        let key = window?.isKeyWindow ?? true
        titleLabel.textColor = Self.nsColor(palette.title.rgb, alpha: palette.title.alpha * (key ? 1 : 0.55))
    }

    /// Fills the frame around the card only, so a translucent window is
    /// equally translucent everywhere: the frame, the card and the grid
    /// each cover their own part of the window and nothing is stacked.
    override func draw(_ dirtyRect: NSRect) {
        guard let context = NSGraphicsContext.current?.cgContext else { return }
        context.clear(dirtyRect)
        context.setFillColor(Self.nsColor(palette.frame, alpha: Double(opacity)).cgColor)
        context.addRect(bounds)
        context.addPath(CardView.outline(card.frame))
        context.fillPath(using: .evenOdd)
    }

    override func resizeSubviews(withOldSize oldSize: NSSize) {
        layoutChrome()
    }

    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        layoutChrome()
        updateTitleColor()
    }

    /// Places the card, the header's title, the grid and the traffic lights.
    func layoutChrome() {
        blurView?.frame = bounds
        let cardFrame = bounds.insetBy(dx: Self.margin, dy: Self.margin)
        card.frame = cardFrame
        let titleHeight = ceil(titleLabel.intrinsicContentSize.height)
        // The traffic lights only take room while they are shown.
        let fullScreen = window?.styleMask.contains(.fullScreen) ?? false
        let titleX = (fullScreen ? Self.trafficLightX : Self.titleX) - Self.margin
        titleLabel.frame = NSRect(
            x: titleX, y: ((Self.headerHeight - titleHeight) / 2).rounded(),
            width: max(0, cardFrame.width - titleX - Self.paddingX), height: titleHeight)
        let grid = NSRect(
            x: Self.paddingX, y: Self.headerHeight,
            width: max(0, cardFrame.width - 2 * Self.paddingX),
            height: max(0, cardFrame.height - Self.headerHeight - Self.paddingY))
        if gridView.frame != grid { gridView.frame = grid }
        card.hole = grid
        needsDisplay = true
        placeTrafficLights()
    }

    /// Moves the traffic lights into the header. AppKit puts them back on
    /// some changes (resizing, leaving full screen), so this runs after each.
    ///
    /// The titlebar container is made as tall as the margin and header, so
    /// the whole header drags the window, and the buttons are placed in it.
    private func placeTrafficLights() {
        guard let window, !window.styleMask.contains(.fullScreen),
              let close = window.standardWindowButton(.closeButton),
              let mini = window.standardWindowButton(.miniaturizeButton),
              let zoom = window.standardWindowButton(.zoomButton),
              let container = close.superview?.superview
        else { return }
        let height = Self.margin + Self.headerHeight
        var frame = container.frame
        frame.size.height = height
        frame.origin.y = window.frame.height - height
        if container.frame != frame { container.frame = frame }
        let spacing = mini.frame.minX - close.frame.minX
        for (i, button) in [close, mini, zoom].enumerated() {
            let origin = NSPoint(
                x: Self.trafficLightX + CGFloat(i) * spacing,
                // The titlebar's coordinates go up from its bottom edge.
                y: (height - Self.trafficLightCenterY - button.frame.height / 2).rounded())
            if button.frame.origin != origin { button.setFrameOrigin(origin) }
        }
    }

    static func nsColor(_ rgb: NeoplexCore.RGBColor, alpha: Double = 1) -> NSColor {
        NSColor(srgbRed: CGFloat((rgb >> 16) & 0xFF) / 255, green: CGFloat((rgb >> 8) & 0xFF) / 255,
                blue: CGFloat(rgb & 0xFF) / 255, alpha: CGFloat(alpha))
    }
}

/// The card behind the grid: nvim's background, rounded, with a hairline
/// edge and, in Glass, a shadow.
@MainActor
private final class CardView: NSView {
    private let fill = CAShapeLayer()
    private let edge = CAShapeLayer()
    /// The grid's frame. The card leaves it unfilled, since the grid draws
    /// its own background there.
    var hole = NSRect.zero {
        didSet { if hole != oldValue { updateEdge() } }
    }

    /// The card's rounded outline for a card at `rect`.
    static func outline(_ rect: NSRect) -> CGPath {
        CGPath(roundedRect: rect, cornerWidth: ChromeView.cornerRadius, cornerHeight: ChromeView.cornerRadius, transform: nil)
    }

    override init(frame: NSRect) {
        super.init(frame: frame)
        wantsLayer = true
        layer?.cornerRadius = ChromeView.cornerRadius
        layer?.cornerCurve = .continuous
        layer?.masksToBounds = false
        fill.fillRule = .evenOdd
        layer?.addSublayer(fill)
        edge.fillColor = nil
        layer?.addSublayer(edge)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("not used") }

    override var isFlipped: Bool { true }
    override var mouseDownCanMoveWindow: Bool { true }

    func apply(_ palette: ChromePalette, opacity: CGFloat) {
        guard let layer else { return }
        fill.fillColor = ChromeView.nsColor(palette.card, alpha: Double(opacity)).cgColor
        edge.strokeColor = ChromeView.nsColor(palette.edge.rgb, alpha: palette.edge.alpha).cgColor
        // A shadow would show through a translucent card, so it's only drawn
        // for an opaque one.
        if let shadow = palette.shadow, opacity >= 1 {
            layer.shadowColor = ChromeView.nsColor(shadow.rgb).cgColor
            layer.shadowOpacity = Float(shadow.alpha)
            layer.shadowRadius = 6
            // Down: the layer is flipped, like the view.
            layer.shadowOffset = CGSize(width: 0, height: 2)
        } else {
            layer.shadowOpacity = 0
        }
        updateEdge()
    }

    override func layout() {
        super.layout()
        updateEdge()
    }

    override func setFrameSize(_ newSize: NSSize) {
        super.setFrameSize(newSize)
        updateEdge()
    }

    override func viewDidChangeBackingProperties() {
        super.viewDidChangeBackingProperties()
        updateEdge()
    }

    /// A one-pixel line just inside the card's rounded edge.
    private func updateEdge() {
        guard let layer else { return }
        let scale = window?.backingScaleFactor ?? 2
        let width = 1 / scale
        edge.contentsScale = scale
        edge.lineWidth = width
        edge.frame = layer.bounds
        fill.frame = layer.bounds
        let outline = CGMutablePath()
        outline.addPath(Self.outline(layer.bounds))
        // A flipped view's layer is flipped too, so the hole's frame is used as is.
        outline.addRect(hole)
        fill.path = outline
        let inset = width / 2
        edge.path = CGPath(roundedRect: layer.bounds.insetBy(dx: inset, dy: inset),
                           cornerWidth: ChromeView.cornerRadius - inset, cornerHeight: ChromeView.cornerRadius - inset,
                           transform: nil)
        layer.shadowPath = Self.outline(layer.bounds)
    }
}
