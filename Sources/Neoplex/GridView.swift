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
    let renderer: Renderer
    private var snapshot: Model?
    /// Draw times since the last summary was logged.
    private var frameStats = FrameStats()

    /// Receives keys in `nvim_input` notation.
    var onInput: ((String) -> Void)?
    var keyTranslator: KeyTranslator { KeyTranslator(optionAsMeta: Preferences.optionAsMeta) }
    /// Text the input method is composing, drawn at the cursor.
    var markedText = NSAttributedString()
    var markedSelection = NSRange(location: 0, length: 0)
    /// The key event being passed through `interpretKeyEvents`.
    var interpretingEvent: NSEvent?
    var cursorPosition: Model.Cursor { snapshot?.cursor ?? Model.Cursor(grid: 1, row: 0, col: 0) }

    init(renderer: Renderer) {
        self.renderer = renderer
        super.init(frame: .zero)
        wantsLayer = true
        layerContentsRedrawPolicy = .onSetNeedsDisplay
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("not used") }

    override var isOpaque: Bool { true }

    /// The view size that fits a grid exactly.
    func size(columns: Int, rows: Int) -> NSSize {
        NSSize(width: (renderer.cellSize.width * CGFloat(columns)).rounded(.up),
               height: (renderer.cellSize.height * CGFloat(rows)).rounded(.up))
    }

    func present(_ snapshot: Model) {
        self.snapshot = snapshot
        needsDisplay = true
    }

    override func draw(_ dirtyRect: NSRect) {
        guard let snapshot, let context = NSGraphicsContext.current?.cgContext else {
            NSColor.black.setFill()
            dirtyRect.fill()
            return
        }
        let start = DispatchTime.now().uptimeNanoseconds
        renderer.draw(snapshot, in: context, size: bounds.size)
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
