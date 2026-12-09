/// One cell of a grid: its text and highlight id.
///
/// `text` is one grapheme cluster, `" "` for a blank, or `""` for the right
/// half of a double-width character (the left half holds the character).
public struct Cell: Sendable, Equatable {
    public var text: String
    public var hlID: Int

    public init(text: String = " ", hlID: Int = 0) {
        self.text = text
        self.hlID = hlID
    }

    public static let blank = Cell()
}

/// A rectangle of cells, addressed as `rows[row][col]`.
///
/// Rows are separate arrays, so a snapshot of the grid is cheap: copying it
/// shares every row, and a later change copies only the rows it touches.
public struct Grid: Sendable, Equatable {
    public let id: GridID
    public private(set) var width: Int
    public private(set) var height: Int
    public internal(set) var rows: [[Cell]]

    public init(id: GridID, width: Int, height: Int) {
        self.id = id
        self.width = max(0, width)
        self.height = max(0, height)
        rows = Array(repeating: Array(repeating: .blank, count: self.width), count: self.height)
    }

    public subscript(row: Int, col: Int) -> Cell {
        rows[row][col]
    }

    /// Changes the size, keeping the cells that still fit. New cells are blank.
    mutating func resize(width newWidth: Int, height newHeight: Int) {
        let newWidth = max(0, newWidth)
        let newHeight = max(0, newHeight)
        if newWidth != width {
            for r in rows.indices {
                if newWidth < width {
                    rows[r].removeLast(width - newWidth)
                } else {
                    rows[r].append(contentsOf: repeatElement(.blank, count: newWidth - width))
                }
            }
        }
        if newHeight < height {
            rows.removeLast(height - newHeight)
        } else if newHeight > height {
            rows.append(contentsOf: repeatElement(Array(repeating: .blank, count: newWidth), count: newHeight - height))
        }
        width = newWidth
        height = newHeight
    }

    mutating func clear() {
        rows = Array(repeating: Array(repeating: .blank, count: width), count: height)
    }

    /// Applies one `grid_line` call.
    ///
    /// A cell without an hl id reuses the id of the cell before it in the
    /// same call. Cells past the right edge are dropped.
    mutating func setLine(row: Int, colStart: Int, cells: [GridLineCell]) {
        guard rows.indices.contains(row) else { return }
        var col = colStart
        var hlID = 0
        rows[row].withUnsafeMutableBufferPointer { line in
            for cell in cells {
                if let id = cell.hlID { hlID = id }
                let value = Cell(text: cell.text, hlID: hlID)
                for _ in 0 ..< max(cell.repeatCount, 0) {
                    guard col >= 0, col < line.count else { return }
                    line[col] = value
                    col += 1
                }
            }
        }
    }

    /// Applies one `grid_scroll` call: moves the region `top..<bottom`,
    /// `left..<right` up by `count` rows (down when `count` is negative).
    ///
    /// The rows scrolled into view keep their old contents; nvim sends
    /// `grid_line` events for them.
    mutating func scroll(top: Int, bottom: Int, left: Int, right: Int, count: Int) {
        let top = max(top, 0), bottom = min(bottom, height)
        let left = max(left, 0), right = min(right, width)
        guard count != 0, top < bottom, left < right else { return }

        let fullWidth = left == 0 && right == width
        func copyRow(from source: Int, to destination: Int) {
            if fullWidth {
                rows[destination] = rows[source]
            } else {
                rows[destination].replaceSubrange(left ..< right, with: rows[source][left ..< right])
            }
        }

        if count > 0 {
            // Content moves up: walk down so each source is read before it is overwritten.
            var dst = top
            while dst + count < bottom {
                copyRow(from: dst + count, to: dst)
                dst += 1
            }
        } else {
            var dst = bottom - 1
            while dst + count >= top {
                copyRow(from: dst + count, to: dst)
                dst -= 1
            }
        }
    }
}
