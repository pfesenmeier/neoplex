import AppKit
import NeoplexCore

// Mouse buttons, the scroll wheel and the pointer shape.
//
// Clicks and drags go to nvim as `nvim_input_mouse` on grid 0, and nvim
// works out the window and the click count. The pointer shape comes from
// nvim's window layout, fetched again whenever the pointer moves after a
// redraw.
extension GridView {
    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        for area in trackingAreas where area.owner === self { removeTrackingArea(area) }
        addTrackingArea(NSTrackingArea(
            rect: .zero,
            options: [.mouseMoved, .mouseEnteredAndExited, .cursorUpdate, .activeInKeyWindow, .inVisibleRect],
            owner: self))
    }

    // MARK: Buttons

    override func mouseDown(with event: NSEvent) { press(.left, event) }
    override func mouseDragged(with event: NSEvent) { drag(.left, event) }
    override func mouseUp(with event: NSEvent) { release(.left, event) }
    override func rightMouseDown(with event: NSEvent) { press(.right, event) }
    override func rightMouseDragged(with event: NSEvent) { drag(.right, event) }
    override func rightMouseUp(with event: NSEvent) { release(.right, event) }
    override func otherMouseDown(with event: NSEvent) {
        if let button = Self.otherButton(event) { press(button, event) }
    }
    override func otherMouseDragged(with event: NSEvent) {
        if let button = Self.otherButton(event) { drag(button, event) }
    }
    override func otherMouseUp(with event: NSEvent) {
        if let button = Self.otherButton(event) { release(button, event) }
    }

    private static func otherButton(_ event: NSEvent) -> MouseInput.Button? {
        switch event.buttonNumber {
        case 2: .middle
        case 3: .x1
        case 4: .x2
        default: nil
        }
    }

    private func press(_ button: MouseInput.Button, _ event: NSEvent) {
        guard let cell = cell(for: event) else { return }
        // A second button pressed while one is held is ignored until both are up.
        guard mouseButton == nil else { return }
        mouseButton = button
        mouseCell = cell
        sendMouse(button, .press, event, cell)
    }

    private func drag(_ button: MouseInput.Button, _ event: NSEvent) {
        guard mouseButton == button, let cell = cell(for: event) else { return }
        // Only whole-cell moves matter to nvim.
        guard mouseCell.map({ $0 != cell }) ?? true else { return }
        mouseCell = cell
        sendMouse(button, .drag, event, cell)
    }

    private func release(_ button: MouseInput.Button, _ event: NSEvent) {
        guard mouseButton == button else { return }
        mouseButton = nil
        let cell = cell(for: event) ?? mouseCell
        mouseCell = nil
        if let cell { sendMouse(button, .release, event, cell) }
    }

    private func sendMouse(_ button: MouseInput.Button, _ action: MouseInput.Action, _ event: NSEvent,
                           _ cell: (row: Int, col: Int)) {
        onMouse?(MouseInput(button: button, action: action, modifiers: KeyPress.Modifiers(event.modifierFlags),
                            row: cell.row, col: cell.col))
    }

    /// The grid cell under the event, clamped to the grid.
    private func cell(for event: NSEvent) -> (row: Int, col: Int)? {
        guard let grid = currentSnapshot?.grids[1] else { return nil }
        let point = convert(event.locationInWindow, from: nil)
        let size = renderer.cellSize
        return MouseInput.cell(x: point.x, y: bounds.height - point.y,
                               cellWidth: size.width, cellHeight: size.height,
                               columns: grid.width, rows: grid.height)
    }

    // MARK: Scrolling

    override func scrollWheel(with event: NSEvent) {
        guard let cell = cell(for: event) else { return }
        let began = event.phase.contains(.began)
        if began { refreshScreenLayout() }
        let delta = ScrollAccumulator.Delta(
            x: event.scrollingDeltaX, y: event.scrollingDeltaY,
            precise: event.hasPreciseScrollingDeltas, began: began)
        let size = renderer.cellSize
        let steps = scrollAccumulator.add(delta, cellWidth: size.width, cellHeight: size.height,
                                          scroll: screenLayout?.mouseScroll ?? MouseScroll())
        let modifiers = KeyPress.Modifiers(event.modifierFlags)
        for (direction, count) in steps {
            for _ in 0 ..< count {
                onMouse?(MouseInput(button: .wheel, action: direction, modifiers: modifiers,
                                    row: cell.row, col: cell.col))
            }
        }
    }

    // MARK: Pointer

    override func mouseEntered(with event: NSEvent) {
        pointerMoved(event)
    }

    override func mouseMoved(with event: NSEvent) {
        pointerMoved(event)
    }

    override func mouseExited(with event: NSEvent) {
        pointerCell = nil
    }

    override func cursorUpdate(with event: NSEvent) {
        pointer.set()
    }

    private func pointerMoved(_ event: NSEvent) {
        guard let cell = cell(for: event) else { return }
        let changed = pointerCell.map { $0 != cell } ?? true
        pointerCell = cell
        refreshScreenLayout()
        if changed {
            updatePointer()
            if currentSnapshot?.options["mousemoveevent"]?.boolValue == true {
                sendMouse(.move, .move, event, cell)
            }
        }
    }

    /// Fetches nvim's window layout if it may have changed since the last fetch.
    func refreshScreenLayout() {
        guard screenLayoutCount != presentCount, !screenLayoutPending, let onLayoutNeeded else { return }
        screenLayoutPending = true
        let count = presentCount
        onLayoutNeeded { [weak self] layout in
            guard let self else { return }
            screenLayoutPending = false
            guard let layout else { return }
            screenLayout = layout
            screenLayoutCount = count
            updatePointer()
        }
    }

    /// Shows the pointer for what lies under it: a text beam over text,
    /// resize arrows over separators and statuslines, an arrow elsewhere.
    private func updatePointer() {
        guard let cell = pointerCell, let layout = screenLayout else { return }
        let shape: NSCursor = switch layout.region(row: cell.row, col: cell.col) {
        case .text: .iBeam
        case .verticalSeparator: .resizeLeftRight
        case .horizontalSeparator: .resizeUpDown
        case .other: .arrow
        }
        guard shape != pointer else { return }
        pointer = shape
        // While a button is down AppKit leaves the pointer alone, so a split
        // being dragged keeps its resize arrows.
        if mouseButton == nil { shape.set() }
    }

    /// Hides the pointer while typing, as 'mousehide' asks (on by default).
    func hidePointerForTyping() {
        guard currentSnapshot?.options["mousehide"]?.boolValue ?? true else { return }
        NSCursor.setHiddenUntilMouseMoves(true)
    }
}
