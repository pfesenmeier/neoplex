import CoreGraphics
import Testing
@testable import NeoplexCore
@testable import NeoplexRender

struct CursorAnimatorTests {
    static func cursor(_ row: Int, _ col: Int, grid: GridID = 1) -> Model.Cursor {
        Model.Cursor(grid: grid, row: row, col: col)
    }

    @Test func firstPositionJumps() {
        var a = CursorAnimator(style: .natural)
        a.move(to: Self.cursor(5, 10), at: 0)
        #expect(a.drawing(at: 0) == .visible)
        #expect(!a.isAnimating(at: 0))
    }

    /// Typing moves the cursor a cell at a time; that never waits on an animation.
    @Test func typingJumps() {
        var a = CursorAnimator(style: .natural)
        a.move(to: Self.cursor(0, 0), at: 0)
        for col in 1 ... 20 {
            a.move(to: Self.cursor(0, col), at: Double(col) * 0.01)
            #expect(a.drawing(at: Double(col) * 0.01).position == nil)
        }
        a.move(to: Self.cursor(0, 18), at: 1)
        #expect(!a.isAnimating(at: 1))
    }

    @Test func longMoveSlidesAndEases() {
        var a = CursorAnimator(style: .natural)
        a.move(to: Self.cursor(0, 0), at: 0)
        a.move(to: Self.cursor(10, 40), at: 1)
        let start = a.drawing(at: 1).position
        #expect(start == CGPoint(x: 0, y: 0))
        let half = a.drawing(at: 1 + AnimationStyle.natural.moveDuration / 2).position
        // Ease-out: past halfway by half the time.
        #expect((half?.x ?? 0) > 20 && (half?.x ?? 0) < 40)
        #expect(a.isAnimating(at: 1.1))
        #expect(a.drawing(at: 1.001 + AnimationStyle.natural.moveDuration) == .visible)
        #expect(!a.isAnimating(at: 2))
    }

    /// A new move mid-slide starts from where the cursor is drawn.
    @Test func retargetStartsFromDrawnPosition() {
        var a = CursorAnimator(style: .natural)
        a.move(to: Self.cursor(0, 0), at: 0)
        a.move(to: Self.cursor(20, 0), at: 1)
        let t = 1 + AnimationStyle.natural.moveDuration / 2
        let middle = a.drawing(at: t).position!
        a.move(to: Self.cursor(0, 30), at: t)
        #expect(a.drawing(at: t).position == middle)
    }

    @Test func offAndOtherGridsJump() {
        var a = CursorAnimator(style: .off)
        a.move(to: Self.cursor(0, 0), at: 0)
        a.move(to: Self.cursor(10, 40), at: 1)
        #expect(!a.isAnimating(at: 1))
        a.style = .snappy
        a.move(to: Self.cursor(0, 0, grid: 2), at: 2)
        #expect(!a.isAnimating(at: 2))
    }

    @Test func turningOffSettles() {
        var a = CursorAnimator(style: .natural)
        a.move(to: Self.cursor(0, 0), at: 0)
        a.move(to: Self.cursor(10, 40), at: 1)
        a.style = .off
        #expect(a.drawing(at: 1) == .visible)
    }

    @Test func blinkFades() {
        var a = CursorAnimator(style: .snappy)
        a.move(to: Self.cursor(0, 0), at: 0)
        a.setVisible(false, at: 1)
        #expect(a.drawing(at: 1).opacity == 1)
        let mid = a.drawing(at: 1 + AnimationStyle.snappy.fadeDuration / 2).opacity
        #expect(mid > 0 && mid < 1)
        #expect(a.drawing(at: 2).opacity == 0)
        a.setVisible(true, at: 3)
        #expect(a.isAnimating(at: 3))
        a.show()
        #expect(a.drawing(at: 3) == .visible)
        #expect(!a.isAnimating(at: 3))
    }

    @Test func blinkWithoutAnimationToggles() {
        var a = CursorAnimator(style: .off)
        a.setVisible(false, at: 1)
        #expect(a.drawing(at: 1).opacity == 0)
        #expect(!a.isAnimating(at: 1))
    }

    @Test func easing() {
        #expect(CursorAnimator.easeOut(0) == 0)
        #expect(CursorAnimator.easeOut(1) == 1)
        #expect(CursorAnimator.easeOut(0.5) > 0.5)
    }
}
