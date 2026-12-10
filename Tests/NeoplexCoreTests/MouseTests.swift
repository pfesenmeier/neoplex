import Testing
@testable import NeoplexCore

struct MouseTests {
    @Test func modifierLetters() {
        #expect(MouseInput(button: .left, action: .press, row: 0, col: 0).modifierString == "")
        let all = MouseInput(button: .left, action: .press, modifiers: [.control, .rightOption, .command, .shift],
                             row: 0, col: 0)
        #expect(all.modifierString == "CADS")
    }

    @Test func pointsToCells() {
        func cell(_ x: Double, _ y: Double) -> [Int] {
            let c = MouseInput.cell(x: x, y: y, cellWidth: 8, cellHeight: 16, columns: 80, rows: 24)
            return [c.row, c.col]
        }
        #expect(cell(0, 0) == [0, 0])
        #expect(cell(7.9, 15.9) == [0, 0])
        #expect(cell(8, 16) == [1, 1])
        // Outside the grid, including the sliver past the last whole cell,
        // lands on the edge.
        #expect(cell(-5, -5) == [0, 0])
        #expect(cell(10_000, 10_000) == [23, 79])
    }

    @Test func mouseScrollOption() {
        #expect(MouseScroll(parsing: "ver:3,hor:6") == MouseScroll(vertical: 3, horizontal: 6))
        #expect(MouseScroll(parsing: "hor:2") == MouseScroll(vertical: 3, horizontal: 2))
        #expect(MouseScroll(parsing: "ver:0,hor:0") == MouseScroll(vertical: 0, horizontal: 0))
        #expect(MouseScroll(parsing: "junk") == MouseScroll())
    }

    func scroll(_ acc: inout ScrollAccumulator, _ delta: ScrollAccumulator.Delta,
                scroll: MouseScroll = MouseScroll(vertical: 1, horizontal: 1)) -> [String] {
        acc.add(delta, cellWidth: 10, cellHeight: 20, scroll: scroll).map { "\($0.0.rawValue)\($0.1)" }
    }

    @Test func trackpadPointsBecomeLines() {
        var acc = ScrollAccumulator()
        #expect(scroll(&acc, .init(x: 0, y: 15, precise: true, began: true)) == [])
        #expect(scroll(&acc, .init(x: 0, y: 15, precise: true)) == ["up1"])
        // 10 points carried over, plus 50, is three lines.
        #expect(scroll(&acc, .init(x: 0, y: 50, precise: true)) == ["up3"])
        #expect(scroll(&acc, .init(x: 0, y: -45, precise: true)) == ["down2"])
    }

    @Test func eachWheelEventCoversMouseScrollLines() {
        var acc = ScrollAccumulator()
        let three = MouseScroll(vertical: 3, horizontal: 6)
        // 3 lines of 20 points make one wheel event.
        #expect(scroll(&acc, .init(x: 0, y: -59, precise: true, began: true), scroll: three) == [])
        #expect(scroll(&acc, .init(x: 0, y: -1, precise: true), scroll: three) == ["down1"])
    }

    @Test func changingDirectionDropsTheRemainder() {
        var acc = ScrollAccumulator()
        #expect(scroll(&acc, .init(x: 0, y: 19, precise: true, began: true)) == [])
        // Without the reset, 19 - 5 would still be short of a line the other way.
        #expect(scroll(&acc, .init(x: 0, y: -20, precise: true)) == ["down1"])
    }

    @Test func gesturesLockToTheirFirstAxis() {
        var acc = ScrollAccumulator()
        #expect(scroll(&acc, .init(x: 3, y: 25, precise: true, began: true)) == ["up1"])
        // Sideways drift in the same gesture, momentum included, is ignored.
        #expect(scroll(&acc, .init(x: 40, y: 1, precise: true)) == [])
        // A new gesture can go sideways.
        #expect(scroll(&acc, .init(x: -25, y: 2, precise: true, began: true)) == ["right2"])
    }

    @Test func mouseWheelLinesAreWheelEvents() {
        var acc = ScrollAccumulator()
        #expect(scroll(&acc, .init(x: 0, y: 1, precise: false)) == ["up1"])
        #expect(scroll(&acc, .init(x: 0, y: 0.4, precise: false)) == [])
        #expect(scroll(&acc, .init(x: 0, y: 0.7, precise: false)) == ["up1"])
        #expect(scroll(&acc, .init(x: 2, y: 0, precise: false)) == ["left2"])
    }

    /// Two windows on the left, one on the right, 'laststatus' 2, 80x24:
    /// what nvim reports after `:vsplit | split`.
    static let splits = ScreenLayout(lines: 24, columns: 80, cmdheight: 1, windows: [
        .init(row: 0, col: 0, height: 11, width: 40),
        .init(row: 12, col: 0, height: 10, width: 40),
        .init(row: 0, col: 41, height: 22, width: 39),
    ])

    @Test func regionsOfSplitWindows() {
        let l = Self.splits
        #expect(l.region(row: 0, col: 0) == .text)
        #expect(l.region(row: 10, col: 39) == .text)
        #expect(l.region(row: 11, col: 5) == .horizontalSeparator)
        #expect(l.region(row: 22, col: 5) == .horizontalSeparator)
        #expect(l.region(row: 22, col: 60) == .horizontalSeparator)
        #expect(l.region(row: 0, col: 40) == .verticalSeparator)
        #expect(l.region(row: 11, col: 40) == .verticalSeparator)
        #expect(l.region(row: 22, col: 40) == .verticalSeparator)
        #expect(l.region(row: 23, col: 5) == .other)
        #expect(l.region(row: 5, col: 79) == .text)
    }

    @Test func noStatuslineMeansTheCommandLine() {
        // 'laststatus' 1 with one window: the row under it is the command line.
        let l = ScreenLayout(lines: 24, columns: 80, cmdheight: 1, windows: [.init(row: 0, col: 0, height: 23, width: 80)])
        #expect(l.region(row: 22, col: 0) == .text)
        #expect(l.region(row: 23, col: 0) == .other)
    }

    @Test func tablineWinbarAndFloats() {
        let l = ScreenLayout(lines: 24, columns: 80, cmdheight: 1, windows: [
            .init(row: 1, col: 0, winbar: 1, height: 20, width: 80),
            .init(row: 5, col: 10, height: 3, width: 20, floating: true),
        ])
        #expect(l.region(row: 0, col: 3) == .other)
        #expect(l.region(row: 1, col: 3) == .other)
        #expect(l.region(row: 2, col: 3) == .text)
        #expect(l.region(row: 22, col: 3) == .horizontalSeparator)
        #expect(l.region(row: 23, col: 3) == .other)
        // A float wins over the window below it.
        #expect(l.region(row: 6, col: 15) == .text)
    }

    @Test func parsesTheLuaResult() {
        let value: MsgPackValue = [24, 80, 1, "ver:1,hor:4", [[0, 0, 0, 22, 80, false], [3, 4, 1, 5, 6, true]]]
        let layout = ScreenLayout(value)
        #expect(layout == ScreenLayout(lines: 24, columns: 80, cmdheight: 1, windows: [
            .init(row: 0, col: 0, height: 22, width: 80),
            .init(row: 3, col: 4, winbar: 1, height: 5, width: 6, floating: true),
        ], mouseScroll: MouseScroll(vertical: 1, horizontal: 4)))
        #expect(ScreenLayout([1, 2]) == nil)
    }
}
