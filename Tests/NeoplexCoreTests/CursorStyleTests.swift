import Testing
@testable import NeoplexCore

struct CursorStyleTests {
    func info(_ shape: ModeInfo.CursorShape?, percentage: Int? = nil, attr: Int? = nil,
              blink: (Int, Int, Int)? = nil) -> ModeInfo {
        var i = ModeInfo()
        i.cursorShape = shape
        i.cellPercentage = percentage
        i.attrID = attr
        if let blink { (i.blinkWait, i.blinkOn, i.blinkOff) = blink }
        return i
    }

    @Test func followsTheCurrentMode() {
        var m = Model()
        m.apply(.modeInfoSet(cursorStyleEnabled: true, modes: [
            info(.block),
            info(.vertical, percentage: 25, attr: 7),
            info(.horizontal, percentage: 20),
        ]))
        #expect(m.cursorStyle == CursorStyle(shape: .block))
        m.apply(.modeChange(mode: "insert", index: 1))
        #expect(m.cursorStyle == CursorStyle(shape: .vertical, cellPercentage: 25, attrID: 7))
        m.apply(.modeChange(mode: "replace", index: 2))
        #expect(m.cursorStyle == CursorStyle(shape: .horizontal, cellPercentage: 20))
    }

    @Test func blockWhenStylingIsOffOrTheIndexIsUnknown() {
        var m = Model()
        m.apply(.modeInfoSet(cursorStyleEnabled: false, modes: [info(.vertical, percentage: 25)]))
        #expect(m.cursorStyle == .block)
        m.apply(.modeInfoSet(cursorStyleEnabled: true, modes: [info(.vertical, percentage: 25)]))
        m.apply(.modeChange(mode: "insert", index: 5))
        #expect(m.cursorStyle == .block)
    }

    @Test func missingPercentageUsesTheTUIDefaults() {
        #expect(CursorStyle(info(.vertical)).cellPercentage == 25)
        #expect(CursorStyle(info(.horizontal, percentage: 0)).cellPercentage == 25)
        #expect(CursorStyle(info(nil)).cellPercentage == 100)
        #expect(CursorStyle(info(.vertical, percentage: 250)).cellPercentage == 100)
    }

    @Test func anyZeroBlinkTimingTurnsBlinkingOff() {
        #expect(CursorStyle(info(.block, blink: (700, 400, 250))).blink == CursorStyle.Blink(wait: 700, on: 400, off: 250))
        #expect(CursorStyle(info(.block, blink: (0, 400, 250))).blink == nil)
        #expect(CursorStyle(info(.block, blink: (700, 0, 250))).blink == nil)
        #expect(CursorStyle(info(.block)).blink == nil)
    }
}
