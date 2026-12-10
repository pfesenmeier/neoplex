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

struct ChromePaletteTests {
    static func close(_ a: RGBColor, _ b: RGBColor, within: Int = 3) -> Bool {
        (0 ..< 3).allSatisfy { i in abs(Int((a >> (8 * i)) & 0xFF) - Int((b >> (8 * i)) & 0xFF)) <= within }
    }

    /// Rex's measured colors (docs/design/rex.md), from the same backgrounds.
    @Test func matchesRex() {
        let darkGlass = ChromePalette(background: 0x171B1E, darkAppearance: true, style: .glass, tinted: true)
        #expect(darkGlass.isDark)
        #expect(Self.close(darkGlass.frame, 0x27282A, within: 4))
        #expect(darkGlass.shadow != nil)
        let lightGlass = ChromePalette(background: 0xFFFFFF, darkAppearance: false, style: .glass, tinted: true)
        #expect(!lightGlass.isDark)
        #expect(Self.close(lightGlass.frame, 0xF0F0F0))
        let darkClassic = ChromePalette(background: 0x14181B, darkAppearance: true, style: .classic, tinted: true)
        #expect(Self.close(darkClassic.frame, 0x101417))
        #expect(darkClassic.shadow == nil)
    }

    @Test func tintFollowsBackgroundNotAppearance() {
        let p = ChromePalette(background: 0xFDF6E3, darkAppearance: true, style: .glass, tinted: true)
        #expect(!p.isDark)
        let untinted = ChromePalette(background: 0xFDF6E3, darkAppearance: true, style: .glass, tinted: false)
        #expect(untinted.isDark)
        #expect(untinted.card == 0xFDF6E3)
    }

    @Test func mixAndLuminance() {
        #expect(ChromePalette.mix(0x000000, 0xFFFFFF, 0.5) == 0x808080)
        #expect(ChromePalette.luminance(0x000000) == 0)
        #expect(abs(ChromePalette.luminance(0xFFFFFF) - 1) < 0.001)
        #expect(ChromePalette.luminance(0x777777) < 0.5 && ChromePalette.luminance(0x888888) > 0.5)
    }
}
