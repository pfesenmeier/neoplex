import Testing
@testable import NeoplexCore

struct TextSizeTests {
    func size(_ value: String?) -> Double? { value.flatMap { GuiFont(parsing: $0).size } }

    @Test func biggerSmallerAndReset() {
        var t = TextSize(defaultSize: 13)
        t.guifontChanged(to: "Menlo:h14")
        let bigger = t.value(for: .bigger, current: "Menlo:h14", inUse: GuiFont(entries: []), noneFound: false)
        #expect(bigger == "Menlo:h15")
        let r1 = t.guifontChanged(to: bigger!)
        #expect(!r1, "our own echo isn't a change by the user")
        let r2 = t.value(for: .reset, current: bigger!, inUse: GuiFont(entries: []), noneFound: false)
        #expect(size(r2) == 14)
    }

    @Test func quickPressesAddUpBeforeNvimAnswers() {
        var t = TextSize(defaultSize: 13)
        t.guifontChanged(to: "Menlo:h13")
        _ = t.value(for: .bigger, current: "Menlo:h13", inUse: GuiFont(entries: []), noneFound: false)
        let r3 = t.value(for: .bigger, current: "Menlo:h13", inUse: GuiFont(entries: []), noneFound: false)
        #expect(size(r3) == 15)
    }

    @Test func droppedEchoesLeaveNothingBehind() {
        var t = TextSize(defaultSize: 13)
        t.guifontChanged(to: "Menlo:h13")
        // ⌘+ ⌘+ then ⌘− ⌘−, both answered in frames that were never drawn:
        // guifont never seems to change at all.
        for change in [TextSize.Change.bigger, .bigger, .smaller, .smaller] {
            _ = t.value(for: change, current: "Menlo:h13", inUse: GuiFont(entries: []), noneFound: false)
        }
        // A later ⌘+ ⌘+ with only the last echo seen: still ours, so ⌘0 goes
        // back to the config's 13.
        _ = t.value(for: .bigger, current: "Menlo:h13", inUse: GuiFont(entries: []), noneFound: false)
        let last = t.value(for: .bigger, current: "Menlo:h13", inUse: GuiFont(entries: []), noneFound: false)!
        let r4 = t.guifontChanged(to: last)
        #expect(!r4)
        #expect(t.baseSize == 13)
        let r5 = t.value(for: .reset, current: last, inUse: GuiFont(entries: []), noneFound: false)
        #expect(size(r5) == 13)
    }

    @Test func aChangeByTheUserBecomesTheNewBase() {
        var t = TextSize(defaultSize: 13)
        t.guifontChanged(to: "Menlo:h13")
        _ = t.value(for: .bigger, current: "Menlo:h13", inUse: GuiFont(entries: []), noneFound: false)
        let r6 = t.guifontChanged(to: "Monaco:h11")
        #expect(r6)
        #expect(t.baseSize == 11)
        // And the next press starts from the user's font, not the one sent before.
        let r7 = t.value(for: .bigger, current: "Monaco:h11", inUse: GuiFont(entries: []), noneFound: false)
        #expect(r7 == "Monaco:h12")
    }

    @Test func startsFromTheFontInUseWhenGuifontNamesNone() {
        var t = TextSize(defaultSize: 13)
        let menlo = GuiFont(entries: [GuiFont.Entry(name: "Menlo", size: 13)])
        let r8 = t.value(for: .bigger, current: "", inUse: menlo, noneFound: false)
        #expect(r8 == "Menlo:h14")
        var missing = TextSize(defaultSize: 13)
        missing.guifontChanged(to: "Nope:h20")
        let r9 = missing.value(for: .bigger, current: "Nope:h20", inUse: menlo, noneFound: true)
        #expect(r9 == "Menlo:h14")
    }

    @Test func smallerStopsAtTheMinimum() {
        var t = TextSize(defaultSize: 13)
        t.guifontChanged(to: "Menlo:h6")
        let r10 = t.value(for: .smaller, current: "Menlo:h6", inUse: GuiFont(entries: []), noneFound: false)
        #expect(r10 == nil)
    }
}
