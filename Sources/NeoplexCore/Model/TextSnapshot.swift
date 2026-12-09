extension Model {
    /// A plain-text picture of the model, for replay tests and `neoplex-replay`.
    ///
    /// Each grid prints as its rows of text between `|` bars, with the cursor
    /// marked on its row. Wide characters print once (their `""` right half
    /// is skipped), so such a row looks one column short. Below the text,
    /// every row with a non-default highlight lists its runs as
    /// `hl×count`. Then the highlight table, by id, as nvim defined it.
    public func textSnapshot(highlightTable: Bool = true) -> String {
        var out: [String] = []
        out.append("cursor grid=\(cursor.grid) row=\(cursor.row) col=\(cursor.col) mode=\(mode)")
        out.append("colors fg=#\(hex(defaultColors.foreground)) bg=#\(hex(defaultColors.background)) sp=#\(hex(defaultColors.special))")

        for id in grids.keys.sorted() {
            let grid = grids[id]!
            out.append("grid \(id) \(grid.width)x\(grid.height)")
            for (r, row) in grid.rows.enumerated() {
                let text = row.map(\.text).joined()
                let mark = cursor.grid == id && cursor.row == r ? " <" : ""
                out.append("|\(text)|\(mark)")
            }
            for (r, row) in grid.rows.enumerated() {
                var runs: [(id: Int, count: Int)] = []
                for cell in row {
                    if let last = runs.last, last.id == cell.hlID {
                        runs[runs.count - 1].count += 1
                    } else {
                        runs.append((cell.hlID, 1))
                    }
                }
                if runs.count == 1 && runs[0].id == 0 { continue }
                out.append("hl \(r): " + runs.map { "\($0.id)×\($0.count)" }.joined(separator: " "))
            }
        }

        if highlightTable {
            // Only ids the grids use, so the snapshot doesn't change with
            // highlights nvim defines but never draws.
            let used = Set(grids.values.flatMap { $0.rows.joined().map(\.hlID) })
            for id in highlights.keys.sorted() where used.contains(id) {
                out.append("attr \(id): \(Self.describe(highlights[id]!))")
            }
        }
        return out.joined(separator: "\n") + "\n"
    }

    static func describe(_ a: HighlightAttributes) -> String {
        var parts: [String] = []
        if let fg = a.foreground { parts.append("fg=#" + hex(fg)) }
        if let bg = a.background { parts.append("bg=#" + hex(bg)) }
        if let sp = a.special { parts.append("sp=#" + hex(sp)) }
        if a.bold { parts.append("bold") }
        if a.italic { parts.append("italic") }
        if a.reverse { parts.append("reverse") }
        if a.strikethrough { parts.append("strikethrough") }
        if let u = a.underline { parts.append(u.rawValue) }
        return parts.isEmpty ? "(default)" : parts.joined(separator: " ")
    }
}
