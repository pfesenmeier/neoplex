import CoreGraphics
import NeoplexCore

/// How the app animates: one setting for every animation, following Rex's
/// Animation style. Reduce Motion forces it off (the app decides that).
public enum AnimationStyle: String, CaseIterable, Sendable {
    case snappy
    case natural
    case off

    public var title: String {
        switch self {
        case .snappy: "Snappy"
        case .natural: "Natural"
        case .off: "Off"
        }
    }

    /// How long the cursor takes to slide to a new cell, in seconds.
    var moveDuration: Double {
        switch self {
        case .snappy: 0.08
        case .natural: 0.15
        case .off: 0
        }
    }

    /// How long a blink takes to fade in or out, in seconds.
    var fadeDuration: Double {
        switch self {
        case .snappy: 0.06
        case .natural: 0.12
        case .off: 0
        }
    }
}

/// Moves the cursor smoothly from cell to cell and fades it as it blinks.
///
/// Times are seconds on any steady clock (the app uses `CACurrentMediaTime`).
/// The animator only says how to draw the cursor at a given time; the view
/// asks for frames while `isAnimating` is true.
///
/// Typing never waits on an animation: a move of a cell or two along the
/// same row (typing, `h`, `l`, backspace) jumps, and so does any move while
/// the style is off. Longer moves slide, starting from wherever the cursor
/// is drawn at that moment, so a jump that lands mid-slide carries on from
/// there instead of snapping back.
public struct CursorAnimator {
    public var style: AnimationStyle {
        didSet { if style == .off { settle() } }
    }

    /// A move this many columns or fewer, along one row, jumps.
    static let jumpColumns = 2

    private var target: Model.Cursor?
    private var from = CGPoint.zero
    private var to = CGPoint.zero
    private var moveStart = -Double.infinity

    private var opacityFrom: CGFloat = 1
    private var opacityTo: CGFloat = 1
    private var fadeStart = -Double.infinity

    public init(style: AnimationStyle) {
        self.style = style
    }

    /// The cursor moved to `cursor`.
    public mutating func move(to cursor: Model.Cursor, at time: Double) {
        guard cursor != target else { return }
        let point = CGPoint(x: cursor.col, y: cursor.row)
        defer { target = cursor }
        guard let old = target, style != .off, old.grid == cursor.grid,
              !(old.row == cursor.row && abs(old.col - cursor.col) <= Self.jumpColumns)
        else {
            from = point
            to = point
            moveStart = -.infinity
            return
        }
        from = position(at: time)
        to = point
        moveStart = time
    }

    /// The blink turned the cursor on or off. It fades there unless the
    /// style is off.
    public mutating func setVisible(_ visible: Bool, at time: Double) {
        let goal: CGFloat = visible ? 1 : 0
        guard goal != opacityTo else { return }
        opacityFrom = opacity(at: time)
        opacityTo = goal
        fadeStart = style == .off ? -.infinity : time
    }

    /// Shows the cursor in full at once, for example after typing.
    public mutating func show() {
        opacityFrom = 1
        opacityTo = 1
        fadeStart = -.infinity
    }

    /// Ends any animation where it was heading.
    public mutating func settle() {
        from = to
        moveStart = -.infinity
        opacityFrom = opacityTo
        fadeStart = -.infinity
    }

    /// How to draw the cursor at `time`.
    public func drawing(at time: Double) -> CursorDrawing {
        CursorDrawing(opacity: opacity(at: time), position: isMoving(at: time) ? position(at: time) : nil)
    }

    /// True while the cursor is still sliding or fading at `time`.
    public func isAnimating(at time: Double) -> Bool {
        isMoving(at: time) || progress(since: fadeStart, duration: style.fadeDuration, at: time) < 1
    }

    private func isMoving(at time: Double) -> Bool {
        progress(since: moveStart, duration: style.moveDuration, at: time) < 1
    }

    private func position(at time: Double) -> CGPoint {
        let t = Self.easeOut(progress(since: moveStart, duration: style.moveDuration, at: time))
        return CGPoint(x: from.x + (to.x - from.x) * t, y: from.y + (to.y - from.y) * t)
    }

    private func opacity(at time: Double) -> CGFloat {
        let t = Self.easeOut(progress(since: fadeStart, duration: style.fadeDuration, at: time))
        return opacityFrom + (opacityTo - opacityFrom) * t
    }

    /// 0 at `start`, 1 once `duration` has passed.
    private func progress(since start: Double, duration: Double, at time: Double) -> CGFloat {
        guard duration > 0, start.isFinite else { return 1 }
        return CGFloat(min(1, max(0, (time - start) / duration)))
    }

    /// Cubic ease-out: fast at first, settling gently.
    static func easeOut(_ t: CGFloat) -> CGFloat {
        let u = 1 - t
        return 1 - u * u * u
    }
}
