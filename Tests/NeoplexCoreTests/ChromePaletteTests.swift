import Foundation
import Testing
@testable import NeoplexCore

struct ChromePaletteTests {
    static func close(_ a: RGBColor, _ b: RGBColor, within: Int = 3) -> Bool {
        (0 ..< 3).allSatisfy { i in
            let shift = 8 * i
            let x = Int((a >> shift) & 0xFF)
            let y = Int((b >> shift) & 0xFF)
            return abs(x - y) <= within
        }
    }

    /// Rex's measured colors, from the same backgrounds.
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
