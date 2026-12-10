import AppKit
import CoreText
import NeoplexCore

// Keyboard input and the text input system (dead keys, IME).
//
// Keys with Control, Command or a Meta Option, and named keys (arrows,
// Return, F-keys…), are translated straight to nvim notation. Everything
// else goes through `interpretKeyEvents`, so dead keys and input methods
// can compose text; what they commit arrives in `insertText`.
extension GridView {
    override var acceptsFirstResponder: Bool { true }

    override func keyDown(with event: NSEvent) {
        hidePointerForTyping()
        // While composing, every key belongs to the input method.
        if hasMarkedText() { return interpret(event) }
        switch keyTranslator.translate(KeyPress(event)) {
        case let .input(keys): onInput?(keys)
        case .text: interpret(event)
        // The menu didn't take it (⌘N, ⌘, have no item yet), so it beeps.
        case .appShortcut: super.keyDown(with: event)
        }
    }

    /// Cmd chords arrive here before the menu sees them. Everything except
    /// the app's own shortcuts goes to nvim as `<D-…>`.
    override func performKeyEquivalent(with event: NSEvent) -> Bool {
        guard event.type == .keyDown, event.modifierFlags.contains(.command),
              window?.firstResponder === self, !hasMarkedText()
        else { return super.performKeyEquivalent(with: event) }
        if case let .input(keys) = keyTranslator.translate(KeyPress(event)) {
            onInput?(keys)
            return true
        }
        return false
    }

    override func resignFirstResponder() -> Bool {
        if hasMarkedText() {
            inputContext?.discardMarkedText()
            setMarked(NSAttributedString(), selection: NSRange(location: 0, length: 0))
        }
        return super.resignFirstResponder()
    }

    private func interpret(_ event: NSEvent) {
        interpretingEvent = event
        defer { interpretingEvent = nil }
        interpretKeyEvents([event])
    }

    func setMarked(_ text: NSAttributedString, selection: NSRange) {
        markedText = text
        markedSelection = selection
        markedTextView.isHidden = text.length == 0
        markedTextView.needsDisplay = true
    }

    /// Draws the text being composed over the grid at the cursor, on the
    /// default background, underlined, with the IME's selection underlined
    /// thicker.
    func drawMarkedText(_ snapshot: NeoplexCore.Model, in context: CGContext) {
        guard markedText.length > 0, snapshot.cursor.grid == 1 else { return }
        let cell = renderer.cellSize
        let colors = snapshot.defaultColors
        let font = renderer.font
        let line = markedLine(color: NSColor(cgColor: .rgb(colors.foreground)) ?? .white)
        let width = CGFloat(CTLineGetTypographicBounds(line, nil, nil, nil))

        let x = CGFloat(snapshot.cursor.col) * cell.width
        let bottom = bounds.height - CGFloat(snapshot.cursor.row + 1) * cell.height
        let cells = max(1, (width / cell.width).rounded(.up))
        context.saveGState()
        defer { context.restoreGState() }
        context.setFillColor(.rgb(colors.background))
        context.fill(CGRect(x: x, y: bottom, width: cells * cell.width, height: cell.height))

        let ascent = CTFontGetAscent(font)
        let descent = CTFontGetDescent(font)
        let baseline = bottom + ((cell.height - ascent - descent) / 2).rounded() + descent
        context.textMatrix = .identity
        context.textPosition = CGPoint(x: x, y: baseline)
        CTLineDraw(line, context)

        context.setFillColor(.rgb(colors.foreground))
        context.fill(CGRect(x: x, y: bottom + 1, width: width, height: 1))
        if markedSelection.length > 0 {
            let start = CTLineGetOffsetForStringIndex(line, markedSelection.location, nil)
            let end = CTLineGetOffsetForStringIndex(line, NSMaxRange(markedSelection), nil)
            context.fill(CGRect(x: x + start, y: bottom, width: end - start, height: 2))
        }
    }

    /// The marked text laid out in the grid font.
    private func markedLine(color: NSColor = .white) -> CTLine {
        CTLineCreateWithAttributedString(NSAttributedString(string: markedText.string, attributes: [
            .font: renderer.font,
            .foregroundColor: color,
        ]))
    }

    /// Where `range` of the marked text sits on screen, so the IME puts its
    /// candidate window under the part being converted. With no marked text
    /// this is the cursor cell.
    private func screenRect(forMarkedRange range: NSRange) -> NSRect {
        let cell = renderer.cellSize
        let cursor = cursorPosition
        var start: CGFloat = 0
        var width = cell.width
        if hasMarkedText(), range.location != NSNotFound {
            let line = markedLine()
            let length = markedText.length
            let lower = min(range.location, length)
            let upper = min(NSMaxRange(range), length)
            start = CTLineGetOffsetForStringIndex(line, lower, nil)
            width = max(cell.width, CTLineGetOffsetForStringIndex(line, upper, nil) - start)
        }
        var rect = NSRect(x: CGFloat(cursor.col) * cell.width + start,
                          y: bounds.height - CGFloat(cursor.row + 1) * cell.height,
                          width: width, height: cell.height)
        // Between a window resize and nvim's matching grid_resize the cursor
        // can sit outside the view; keep the candidate window next to it anyway.
        rect.origin.x = min(max(rect.origin.x, 0), max(0, bounds.width - rect.width))
        rect.origin.y = min(max(rect.origin.y, 0), max(0, bounds.height - rect.height))
        guard let window else { return rect }
        return window.convertToScreen(convert(rect, to: nil))
    }
}

extension GridView: @preconcurrency NSTextInputClient {
    func insertText(_ string: Any, replacementRange: NSRange) {
        let text = (string as? NSAttributedString)?.string ?? (string as? String) ?? ""
        if hasMarkedText() { setMarked(NSAttributedString(), selection: NSRange(location: 0, length: 0)) }
        guard !text.isEmpty else { return }
        onInput?(KeyTranslator.escape(text))
    }

    func setMarkedText(_ string: Any, selectedRange: NSRange, replacementRange: NSRange) {
        let text = (string as? NSAttributedString) ?? NSAttributedString(string: (string as? String) ?? "")
        setMarked(text, selection: selectedRange)
    }

    /// Accepts the composition as it stands.
    func unmarkText() {
        let text = markedText.string
        setMarked(NSAttributedString(), selection: NSRange(location: 0, length: 0))
        if !text.isEmpty { onInput?(KeyTranslator.escape(text)) }
    }

    func hasMarkedText() -> Bool { markedText.length > 0 }

    func markedRange() -> NSRange {
        hasMarkedText() ? NSRange(location: 0, length: markedText.length) : NSRange(location: NSNotFound, length: 0)
    }

    func selectedRange() -> NSRange { NSRange(location: 0, length: 0) }

    func validAttributesForMarkedText() -> [NSAttributedString.Key] { [] }

    func attributedSubstring(forProposedRange range: NSRange, actualRange: NSRangePointer?) -> NSAttributedString? { nil }

    func characterIndex(for point: NSPoint) -> Int { NSNotFound }

    func firstRect(forCharacterRange range: NSRange, actualRange: NSRangePointer?) -> NSRect {
        actualRange?.pointee = range
        return screenRect(forMarkedRange: range)
    }

    /// A key the input system turned into an editing command rather than
    /// text. Send it as a chord, so e.g. an Option key that types nothing
    /// still reaches nvim as `<M-…>`.
    override func doCommand(by selector: Selector) {
        guard let event = interpretingEvent, selector != Selector(("noop:")) else { return }
        if case let .input(keys) = KeyTranslator(optionAsMeta: .both).translate(KeyPress(event)) {
            onInput?(keys)
        }
    }
}
