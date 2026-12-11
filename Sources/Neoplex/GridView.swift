import AppKit
import NeoplexCore
import NeoplexRender
import QuartzCore

/// Shows the newest model snapshot through a renderer backend.
///
/// Snapshots arrive once per flush, and the view draws at most once per
/// display refresh, always from the newest snapshot; the ones in between
/// are dropped. The CoreText backend draws in `draw(_:)`, which AppKit
/// coalesces. The Metal backend draws into a `MetalGridView` on the view's
/// display link, which runs only while there is something new to show or
/// the cursor is animating (M8); for CoreText the link only asks for draws
/// while the cursor animates.
@MainActor
final class GridView: NSView {
    /// Replaced when `guifont` or `linespace` changes, or the backend does.
    var renderer: Renderer {
        didSet { rendererChanged() }
    }
    private var snapshot: Model?
    /// Draw times since the last summary was logged: CPU time in the
    /// backend, and for Metal the GPU time and the time from a snapshot
    /// arriving to its frame being on screen.
    private var frameStats = FrameStats()
    private var gpuStats = FrameStats()
    private var latencyStats = FrameStats()
    private var waitStats = FrameStats()

    /// Set while the Metal backend is in use.
    private var metalView: MetalGridView?
    /// Paces Metal frames, and any backend's frames while the cursor animates.
    private var displayLink: CADisplayLink?
    /// A Metal frame is due at the next display refresh.
    private var frameNeeded = false
    /// When the oldest snapshot not yet drawn arrived, on
    /// `CACurrentMediaTime`'s clock. Nil when the frame is only a cursor blink.
    private var snapshotTime: CFTimeInterval?
    let markedTextView = MarkedTextView()

    /// Receives keys in `nvim_input` notation.
    var onInput: ((String) -> Void)?
    /// Receives the grid size that fits the view, whenever the view's size
    /// changes. During a live resize it is sent at most every `resizeInterval`.
    var onResize: ((_ columns: Int, _ rows: Int) -> Void)?
    private static let resizeInterval: TimeInterval = 0.05
    private var resizePending = false

    /// False while a blinking cursor is in its off phase.
    private var cursorOn = true
    private var blinkTimer: Timer?
    /// Slides the cursor between cells and fades its blink.
    private var cursorAnimator = CursorAnimator(style: .off)
    /// The app's animation style, already off when Reduce Motion is on.
    var animationStyle: AnimationStyle {
        get { cursorAnimator.style }
        set {
            cursorAnimator.style = newValue
            requestFrame()
        }
    }
    /// How the cursor is drawn right now.
    private var cursorDrawing: CursorDrawing { cursorAnimator.drawing(at: CACurrentMediaTime()) }
    var keyTranslator: KeyTranslator { KeyTranslator(optionAsMeta: Preferences.optionAsMeta) }
    /// Text the input method is composing, drawn at the cursor.
    var markedText = NSAttributedString()
    var markedSelection = NSRange(location: 0, length: 0)
    /// The key event being passed through `interpretKeyEvents`.
    var interpretingEvent: NSEvent?
    var cursorPosition: Model.Cursor { snapshot?.cursor ?? Model.Cursor(grid: 1, row: 0, col: 0) }
    /// The newest snapshot, for the mouse code.
    var currentSnapshot: Model? { snapshot }
    /// Counts snapshots shown, so the mouse code knows when its layout may be stale.
    private(set) var presentCount = 0

    // Mouse state, used by GridView+Mouse.swift.
    /// Receives mouse events for `nvim_input_mouse`.
    var onMouse: ((MouseInput) -> Void)?
    /// Asks for nvim's window layout; the answer comes on the main thread.
    var onLayoutNeeded: ((@escaping @MainActor (ScreenLayout?) -> Void) -> Void)?
    var screenLayout: ScreenLayout?
    /// The `presentCount` the layout was fetched at.
    var screenLayoutCount = -1
    var screenLayoutPending = false
    /// The button held down, and the cell it last reported.
    var mouseButton: MouseInput.Button?
    var mouseCell: (row: Int, col: Int)?
    /// The cell the pointer is over while no button is down.
    var pointerCell: (row: Int, col: Int)?
    var pointer = NSCursor.iBeam
    var scrollAccumulator = ScrollAccumulator()

    init(renderer: Renderer) {
        self.renderer = renderer
        super.init(frame: .zero)
        wantsLayer = true
        layerContentsRedrawPolicy = .onSetNeedsDisplay
        // Until the next draw, keep the old frame pinned top-left so a shrink
        // crops it, as a terminal does, instead of squashing it to fit.
        layerContentsPlacement = .topLeft
        markedTextView.grid = self
        addSubview(markedTextView)
        rendererChanged()
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("not used") }

    override var isOpaque: Bool { backgroundAlpha >= 1 }

    /// How opaque nvim's default background is drawn, below 1 when the
    /// window is translucent.
    var backgroundAlpha: CGFloat = 1 {
        didSet {
            guard backgroundAlpha != oldValue else { return }
            renderer.backgroundAlpha = backgroundAlpha
            metalView?.metalLayer.isOpaque = backgroundAlpha >= 1
            needsDisplay = true
            requestFrame()
        }
    }

    // Under Metal this view draws nothing itself, so it has no backing store:
    // one would hold stale pixels (this view is opaque, so AppKit never
    // clears it), and they show through while a growing window uncovers
    // space the last Metal frame doesn't cover. The layer is filled with
    // nvim's background instead, but only in an opaque window: in a
    // translucent one it would sit under the Metal frame's own translucent
    // background and make the grid less see-through than the chrome.
    override var wantsUpdateLayer: Bool { metalView != nil }

    override func updateLayer() {
        guard backgroundAlpha >= 1 else {
            layer?.backgroundColor = nil
            return
        }
        let rgb = snapshot?.defaultColors.background ?? Model.DefaultColors.initial.background
        layer?.backgroundColor = ChromeView.nsColor(rgb).cgColor
    }

    /// The view size that fits a grid exactly.
    func size(columns: Int, rows: Int) -> NSSize {
        NSSize(width: (renderer.cellSize.width * CGFloat(columns)).rounded(.up),
               height: (renderer.cellSize.height * CGFloat(rows)).rounded(.up))
    }

    /// How many cells fit in the view as it is now.
    var fittingGridSize: (columns: Int, rows: Int) { renderer.gridSize(fitting: bounds.size) }

    func present(_ snapshot: Model) {
        let old = self.snapshot
        self.snapshot = snapshot
        presentCount += 1
        if snapshotTime == nil { snapshotTime = CACurrentMediaTime() }
        cursorAnimator.move(to: snapshot.cursor, at: CACurrentMediaTime())
        // The blink starts over when the cursor moves or changes style, so it
        // is always visible right after typing.
        if old?.cursor != snapshot.cursor || old?.cursorStyle != snapshot.cursorStyle {
            restartBlink()
        }
        if markedText.length > 0 { markedTextView.needsDisplay = true }
        // Under Metal the layer's own color shows wherever the Metal frame
        // doesn't reach yet, so it follows nvim's background.
        if metalView != nil, old?.defaultColors.background != snapshot.defaultColors.background {
            needsDisplay = true
        }
        requestFrame()
    }

    /// Call when the window becomes or stops being key: only the key window blinks.
    func windowKeyChanged() {
        restartBlink()
        requestFrame()
    }

    /// Asks the backend for a new frame from the current snapshot.
    func requestFrame() {
        guard metalView != nil else {
            needsDisplay = true
            keepAnimating()
            return
        }
        // With the link idle (nothing drawn for a refresh or more), draw now:
        // waking the link first would add up to a refresh of latency. While
        // frames keep coming, the link paces them to one per refresh.
        if let displayLink, displayLink.isPaused {
            displayLink.isPaused = false
            renderMetal()
        } else {
            frameNeeded = true
        }
    }

    /// Sets up the view for the current backend: Metal draws into a layer
    /// of its own on the display link, CoreText into this view.
    private func rendererChanged() {
        if let metal = renderer as? MetalRenderer {
            if metalView == nil {
                let view = MetalGridView(device: metal.device)
                view.frame = bounds
                view.metalLayer.presentsWithTransaction = inLiveResize
                addSubview(view, positioned: .below, relativeTo: markedTextView)
                metalView = view
            }
            metal.onGPUTime = { [weak self] ms in
                DispatchQueue.main.async { MainActor.assumeIsolated { self?.gpuStats.add(milliseconds: ms) } }
            }
        } else if let metalView {
            logFrameStats()
            metalView.removeFromSuperview()
            self.metalView = nil
            frameNeeded = false
            // CoreText draws the background itself, translucent or not.
            layer?.backgroundColor = nil
        }
        if displayLink == nil {
            let link = displayLink(target: self, selector: #selector(displayLinkFired(_:)))
            link.isPaused = true
            link.add(to: .main, forMode: .common)
            displayLink = link
        }
        renderer.backgroundAlpha = backgroundAlpha
        metalView?.metalLayer.isOpaque = backgroundAlpha >= 1
        markedTextView.frame = bounds
        markedTextView.needsDisplay = true
        needsDisplay = true
        requestFrame()
    }

    @objc private func displayLinkFired(_ link: CADisplayLink) {
        guard frameNeeded else {
            // Nothing new: stop until the next snapshot or blink.
            link.isPaused = true
            return
        }
        if metalView != nil {
            renderMetal()
        } else {
            frameNeeded = false
            needsDisplay = true
            keepAnimating()
        }
    }

    /// While the cursor is sliding or fading, asks for another frame at the
    /// next refresh.
    private func keepAnimating() {
        guard cursorAnimator.isAnimating(at: CACurrentMediaTime()), let displayLink else { return }
        frameNeeded = true
        displayLink.isPaused = false
    }

    /// Draws the current snapshot with Metal now. During a live resize the
    /// frame appears in the same Core Animation transaction as the window's
    /// new size, so the two stay in step.
    private func renderMetal() {
        guard let metalView, let metal = renderer as? MetalRenderer, let snapshot else { return }
        frameNeeded = false
        metalView.updateDrawableSize()
        var presented: (@Sendable (CFTimeInterval) -> Void)?
        if let arrived = snapshotTime {
            presented = { [weak self] time in
                DispatchQueue.main.async {
                    MainActor.assumeIsolated { self?.latencyStats.add(milliseconds: (time - arrived) * 1000) }
                }
            }
        }
        snapshotTime = nil
        metal.render(snapshot, size: metalView.bounds.size, scale: metalView.scale, cursor: cursorDrawing,
                     to: metalView.metalLayer, presented: presented)
        keepAnimating()
        frameStats.add(milliseconds: metal.lastCPUTime)
        waitStats.add(milliseconds: metal.lastWaitTime)
        if frameStats.count >= 300 { logFrameStats() }
    }

    private func restartBlink() {
        blinkTimer?.invalidate()
        blinkTimer = nil
        cursorAnimator.show()
        if !cursorOn {
            cursorOn = true
            requestFrame()
        }
        guard let blink = snapshot?.cursorStyle.blink, window?.isKeyWindow == true else { return }
        scheduleBlink(after: blink.wait)
    }

    private func scheduleBlink(after milliseconds: Int) {
        let timer = Timer(timeInterval: Double(milliseconds) / 1000, repeats: false) { [weak self] _ in
            MainActor.assumeIsolated { self?.blinkTick() }
        }
        // Keep blinking while a menu is open or the window is being resized.
        RunLoop.main.add(timer, forMode: .common)
        blinkTimer = timer
    }

    private func blinkTick() {
        guard let blink = snapshot?.cursorStyle.blink else { return restartBlink() }
        cursorOn.toggle()
        cursorAnimator.setVisible(cursorOn, at: CACurrentMediaTime())
        requestFrame()
        scheduleBlink(after: cursorOn ? blink.on : blink.off)
    }

    override func setFrameSize(_ newSize: NSSize) {
        let changed = newSize != frame.size
        super.setFrameSize(newSize)
        guard changed else { return }
        // Redraw the current grid at the new size right away, so space a grow
        // uncovers gets the background without waiting for nvim.
        if metalView != nil {
            metalView?.frame = bounds
            renderMetal()
        } else {
            needsDisplay = true
        }
        if inLiveResize {
            // Throttled rather than debounced, so the grid keeps up while dragging.
            guard !resizePending else { return }
            resizePending = true
            DispatchQueue.main.asyncAfter(deadline: .now() + Self.resizeInterval) { [weak self] in
                MainActor.assumeIsolated { self?.sendResize() }
            }
        } else {
            sendResize()
        }
    }

    // While the window is being resized, frames are presented with the Core
    // Animation transaction that resizes it, so the grid never lags the
    // window's edge. That blocks until the GPU has the frame, so it is off
    // the rest of the time.
    override func viewWillStartLiveResize() {
        super.viewWillStartLiveResize()
        metalView?.metalLayer.presentsWithTransaction = true
    }

    override func viewDidEndLiveResize() {
        super.viewDidEndLiveResize()
        metalView?.metalLayer.presentsWithTransaction = false
        sendResize()
    }

    private func sendResize() {
        resizePending = false
        let size = fittingGridSize
        onResize?(size.columns, size.rows)
    }

    override func draw(_ dirtyRect: NSRect) {
        // The Metal view covers this one, so there is nothing to draw here.
        guard metalView == nil else { return }
        guard let snapshot, let context = NSGraphicsContext.current?.cgContext else {
            NSColor.black.setFill()
            dirtyRect.fill()
            return
        }
        let start = DispatchTime.now().uptimeNanoseconds
        renderer.draw(snapshot, in: context, size: bounds.size, cursor: cursorDrawing)
        frameStats.add(milliseconds: Double(DispatchTime.now().uptimeNanoseconds - start) / 1_000_000)
        if frameStats.count >= 300 { logFrameStats() }
    }

    /// Logs draw times so far and starts a new count.
    func logFrameStats() {
        guard frameStats.count > 0 else { return }
        if metalView != nil {
            Log.info("draw times, Metal: CPU \(frameStats.summary); waiting for a drawable \(waitStats.summary); "
                + "GPU \(gpuStats.summary); snapshot to screen \(latencyStats.summary)")
        } else {
            Log.info("draw times, CoreText: \(frameStats.summary)")
        }
        frameStats.reset()
        gpuStats.reset()
        latencyStats.reset()
        waitStats.reset()
    }
}
