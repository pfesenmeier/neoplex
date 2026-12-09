import Testing
@testable import NeoplexCore

struct ModelTests {
    /// The text of each row of grid 1.
    func text(_ m: Model) -> [String] {
        m.grids[1]!.rows.map { $0.map(\.text).joined() }
    }

    /// A 5x4 grid whose rows read "aaaaa", "bbbbb", "ccccc", "ddddd".
    func lettered() -> Model {
        var m = Model()
        m.apply(.gridResize(grid: 1, width: 5, height: 4))
        for (r, ch) in ["a", "b", "c", "d"].enumerated() {
            m.apply(.gridLine(grid: 1, row: r, colStart: 0, cells: [GridLineCell(text: ch, hlID: r, repeatCount: 5)], wrap: false))
        }
        return m
    }

    @Test func gridLineRepeatsOmittedIdsAndWideHalves() {
        var m = Model()
        m.apply(.gridResize(grid: 1, width: 8, height: 1))
        m.apply(.gridLine(grid: 1, row: 0, colStart: 1, cells: [
            GridLineCell(text: "a", hlID: 5),
            GridLineCell(text: "b"),
            GridLineCell(text: "漢", hlID: 6),
            GridLineCell(text: ""),
            GridLineCell(text: "-", hlID: 0, repeatCount: 2),
        ], wrap: false))
        let row = m.grids[1]!.rows[0]
        #expect(row.map(\.text) == [" ", "a", "b", "漢", "", "-", "-", " "])
        #expect(row.map(\.hlID) == [0, 5, 5, 6, 6, 0, 0, 0])
    }

    @Test func gridLinePastTheEdgeIsDropped() {
        var m = Model()
        m.apply(.gridResize(grid: 1, width: 3, height: 1))
        m.apply(.gridLine(grid: 1, row: 0, colStart: 1, cells: [GridLineCell(text: "x", hlID: 1, repeatCount: 10)], wrap: false))
        m.apply(.gridLine(grid: 1, row: 5, colStart: 0, cells: [GridLineCell(text: "y", hlID: 1)], wrap: false))
        #expect(text(m) == [" xx"])
    }

    @Test func gridLineStartingOffTheGridIsDropped() {
        var m = Model()
        m.apply(.gridResize(grid: 1, width: 3, height: 1))
        m.apply(.gridLine(grid: 1, row: 0, colStart: -1, cells: [GridLineCell(text: "x", hlID: 1, repeatCount: 3)], wrap: false))
        m.apply(.gridLine(grid: 1, row: 0, colStart: 3, cells: [GridLineCell(text: "y", hlID: 1)], wrap: false))
        #expect(text(m) == ["   "])
    }

    @Test func scrollByTheWholeRegionOrMoreMovesNothing() {
        // Every row scrolls out; nvim redraws all of them with grid_line.
        for count in [4, 9, -4, -9] {
            var m = lettered()
            m.apply(.gridScroll(grid: 1, top: 0, bottom: 4, left: 0, right: 5, rows: count))
            #expect(text(m) == ["aaaaa", "bbbbb", "ccccc", "ddddd"], "scroll by \(count)")
        }
    }

    @Test func scrollUpMovesContentUp() {
        var m = lettered()
        m.apply(.gridScroll(grid: 1, top: 0, bottom: 4, left: 0, right: 5, rows: 2))
        // The last two rows keep their old contents until nvim redraws them.
        #expect(text(m) == ["ccccc", "ddddd", "ccccc", "ddddd"])
        #expect(m.grids[1]!.rows[0][0].hlID == 2)
    }

    @Test func scrollDownMovesContentDown() {
        var m = lettered()
        m.apply(.gridScroll(grid: 1, top: 0, bottom: 4, left: 0, right: 5, rows: -1))
        #expect(text(m) == ["aaaaa", "aaaaa", "bbbbb", "ccccc"])
    }

    @Test func scrollRegionLeavesTheRestAlone() {
        var m = lettered()
        // Rows 1..<3, columns 1..<4, as with a vertical split.
        m.apply(.gridScroll(grid: 1, top: 1, bottom: 3, left: 1, right: 4, rows: 1))
        #expect(text(m) == ["aaaaa", "bcccb", "ccccc", "ddddd"])
        m = lettered()
        m.apply(.gridScroll(grid: 1, top: 1, bottom: 3, left: 1, right: 4, rows: -1))
        #expect(text(m) == ["aaaaa", "bbbbb", "cbbbc", "ddddd"])
    }

    @Test func resizeKeepsWhatFitsAndClearBlanks() {
        var m = lettered()
        m.apply(.gridResize(grid: 1, width: 3, height: 2))
        #expect(text(m) == ["aaa", "bbb"])
        m.apply(.gridResize(grid: 1, width: 4, height: 3))
        #expect(text(m) == ["aaa ", "bbb ", "    "])
        m.apply(.gridClear(grid: 1))
        #expect(text(m) == ["    ", "    ", "    "])
        #expect(m.grids[1]!.rows.joined().allSatisfy { $0.hlID == 0 })
    }

    @Test func gridsAreKeyedByID() {
        var m = lettered()
        m.apply(.gridResize(grid: 2, width: 2, height: 2))
        m.apply(.gridLine(grid: 2, row: 0, colStart: 0, cells: [GridLineCell(text: "z", hlID: 0)], wrap: false))
        #expect(text(m)[0] == "aaaaa")
        #expect(m.grids[2]!.rows[0].map(\.text) == ["z", " "])
        m.apply(.gridDestroy(grid: 2))
        #expect(m.grids[2] == nil)
        #expect(m.grids[1] != nil)
    }

    @Test func globalStateIsStored() {
        var m = Model()
        var attrs = HighlightAttributes()
        attrs.bold = true
        m.apply([
            .defaultColorsSet(foreground: 1, background: 2, special: 3),
            .hlAttrDefine(id: 7, attributes: attrs),
            .hlGroupSet(name: "Normal", id: 7),
            .gridCursorGoto(grid: 1, row: 3, col: 4),
            .modeChange(mode: "insert", index: 2),
            .optionSet(name: "guifont", value: "Menlo:h14"),
            .setTitle("t"),
            .flush,
        ])
        #expect(m.defaultColors == .init(foreground: 1, background: 2, special: 3))
        #expect(m.attributes(7).bold)
        #expect(m.attributes(0) == HighlightAttributes())
        #expect(m.highlightGroups["Normal"] == 7)
        #expect(m.cursor == .init(grid: 1, row: 3, col: 4))
        #expect(m.mode == "insert" && m.modeIndex == 2)
        #expect(m.options["guifont"] == "Menlo:h14")
        #expect(m.title == "t")
        #expect(m.flushCount == 1)
    }

    @Test func unsetDefaultColorsFallBackToTheInitialOnes() {
        var m = Model()
        m.apply(.defaultColorsSet(foreground: 0x112233, background: 0x445566, special: 0x778899))
        m.apply(.defaultColorsSet(foreground: nil, background: 0x1C1C1C, special: nil))
        let initial = Model.DefaultColors.initial
        #expect(m.defaultColors == .init(foreground: initial.foreground, background: 0x1C1C1C, special: initial.special))
    }

    @Test func snapshotsAreFrozen() {
        var m = lettered()
        let snapshot = m
        m.apply(.gridLine(grid: 1, row: 0, colStart: 0, cells: [GridLineCell(text: "X", hlID: 0)], wrap: false))
        #expect(text(snapshot)[0] == "aaaaa")
        #expect(text(m)[0] == "Xaaaa")
    }

    @Test func textSnapshotFormat() {
        var m = Model()
        var attrs = HighlightAttributes()
        attrs.foreground = 0x112233
        attrs.underline = .undercurl
        m.apply([
            .gridResize(grid: 1, width: 4, height: 2),
            .hlAttrDefine(id: 1, attributes: attrs),
            .gridLine(grid: 1, row: 1, colStart: 0, cells: [GridLineCell(text: "漢", hlID: 1), GridLineCell(text: ""), GridLineCell(text: "!", hlID: 0)], wrap: false),
            .gridCursorGoto(grid: 1, row: 1, col: 3),
        ])
        #expect(m.textSnapshot() == """
            cursor grid=1 row=1 col=3 mode=normal
            colors fg=#ffffff bg=#000000 sp=#ff0000
            grid 1 4x2
            |    |
            |漢! | <
            hl 1: 1×2 0×2
            attr 1: fg=#112233 undercurl

            """)
    }
}
