import AppKit
import NeoplexCore
import NeoplexRender

/// Shows the newest model snapshot through a renderer backend.
///
/// Snapshots arrive once per flush. AppKit coalesces `needsDisplay`, so the
/// view draws at most once per display refresh, always from the newest
/// snapshot; the ones in between are dropped.
@MainActor
final class GridView: NSView {
    /// Replaced when `guifont` or `linespace` changes.
    var renderer: Renderer {
        didSet { needsDisplay = true }
    }
    private var snapshot: Model?
    /// Draw times since the last summary was logged.
    private var frameStats = FrameStats()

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
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("not used") }

    override var isOpaque: Bool { true }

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
        // The blink starts over when the cursor moves or changes style, so it
        // is always visible right after typing.
        if old?.cursor != snapshot.cursor || old?.cursorStyle != snapshot.cursorStyle {
            restartBlink()
        }
        needsDisplay = true
    }

    /// Call when the window becomes or stops being key: only the key window blinks.
    func windowKeyChanged() {
        restartBlink()
        needsDisplay = true
    }

    private func restartBlink() {
        blinkTimer?.invalidate()
        blinkTimer = nil
        if !cursorOn {
            cursorOn = true
            needsDisplay = true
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
        needsDisplay = true
        scheduleBlink(after: cursorOn ? blink.on : blink.off)
    }

    override func setFrameSize(_ newSize: NSSize) {
        let changed = newSize != frame.size
        super.setFrameSize(newSize)
        guard changed else { return }
        // Redraw the current grid at the new size right away, so space a grow
        // uncovers gets the background without waiting for nvim.
        needsDisplay = true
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

    override func viewDidEndLiveResize() {
        super.viewDidEndLiveResize()
        sendResize()
    }

    private func sendResize() {
        resizePending = false
        let size = fittingGridSize
        onResize?(size.columns, size.rows)
    }

    override func draw(_ dirtyRect: NSRect) {
        guard let snapshot, let context = NSGraphicsContext.current?.cgContext else {
            NSColor.black.setFill()
            dirtyRect.fill()
            return
        }
        let start = DispatchTime.now().uptimeNanoseconds
        renderer.draw(snapshot, in: context, size: bounds.size, cursorVisible: cursorOn)
        drawMarkedText(snapshot, in: context)
        frameStats.add(milliseconds: Double(DispatchTime.now().uptimeNanoseconds - start) / 1_000_000)
        if frameStats.count >= 300 { logFrameStats() }
    }

    /// Logs draw times so far (the M7 baseline) and starts a new count.
    func logFrameStats() {
        guard frameStats.count > 0 else { return }
        Log.info("draw times, CoreText: \(frameStats.summary)")
        frameStats.reset()
    }
}
