using Neoplex.Core.Redraw;

namespace Neoplex.Core.Model;

/// <summary>
/// One cell of a grid: its text and highlight id. <c>Text</c> is one
/// grapheme cluster, " " for a blank, or "" for the right half of a
/// double-width character (the left half holds the character).
/// </summary>
public readonly record struct Cell(string Text, int HlId)
{
    public static readonly Cell Blank = new(" ", 0);
}

/// <summary>A rectangle of cells, addressed as <c>Rows[row][col]</c>.</summary>
/// <remarks>
/// Rows are separate arrays, so a snapshot only copies the outer array: rows
/// are copy-on-write (see <see cref="Clone"/>), as in the Mac app.
/// </remarks>
public sealed class Grid
{
    public int Id { get; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    private Cell[][] _rows;
    /// <summary>Rows shared with a snapshot; copied before the first write.</summary>
    private bool[] _shared;

    public IReadOnlyList<Cell[]> Rows => _rows;

    public Grid(int id, int width, int height)
    {
        Id = id;
        Width = Math.Max(0, width);
        Height = Math.Max(0, height);
        _rows = new Cell[Height][];
        for (int r = 0; r < Height; r++) _rows[r] = BlankRow(Width);
        _shared = new bool[Height];
    }

    private Grid(Grid other)
    {
        Id = other.Id;
        Width = other.Width;
        Height = other.Height;
        _rows = (Cell[][])other._rows.Clone();
        _shared = new bool[Height];
    }

    public Cell this[int row, int col] => _rows[row][col];

    /// <summary>
    /// A frozen copy for the renderer. Both copies share every row; the next
    /// write to a row of this grid copies that row first.
    /// </summary>
    public Grid Clone()
    {
        Array.Fill(_shared, true);
        return new Grid(this);
    }

    private static Cell[] BlankRow(int width)
    {
        var row = new Cell[width];
        Array.Fill(row, Cell.Blank);
        return row;
    }

    private Cell[] Writable(int row)
    {
        if (_shared[row])
        {
            _rows[row] = (Cell[])_rows[row].Clone();
            _shared[row] = false;
        }
        return _rows[row];
    }

    /// <summary>Changes the size, keeping the cells that still fit. New cells are blank.</summary>
    internal void Resize(int newWidth, int newHeight)
    {
        newWidth = Math.Max(0, newWidth);
        newHeight = Math.Max(0, newHeight);
        var rows = new Cell[newHeight][];
        var shared = new bool[newHeight];
        for (int r = 0; r < newHeight; r++)
        {
            if (r < Height)
            {
                if (newWidth == Width)
                {
                    rows[r] = _rows[r];
                    shared[r] = _shared[r];
                }
                else
                {
                    var row = BlankRow(newWidth);
                    Array.Copy(_rows[r], row, Math.Min(Width, newWidth));
                    rows[r] = row;
                }
            }
            else
            {
                rows[r] = BlankRow(newWidth);
            }
        }
        _rows = rows;
        _shared = shared;
        Width = newWidth;
        Height = newHeight;
    }

    internal void Clear()
    {
        for (int r = 0; r < Height; r++) _rows[r] = BlankRow(Width);
        Array.Fill(_shared, false);
    }

    /// <summary>
    /// Applies one <c>grid_line</c> call. A cell without an hl id reuses the id
    /// of the cell before it in the same call. Cells past the right edge are dropped.
    /// </summary>
    internal void SetLine(int row, int colStart, ReadOnlySpan<GridLineCell> cells)
    {
        if (row < 0 || row >= Height) return;
        var line = Writable(row);
        int col = colStart;
        int hlId = 0;
        foreach (var cell in cells)
        {
            if (cell.HlId is int id) hlId = id;
            int count = Math.Max(cell.RepeatCount, 0);
            if (count == 0) continue;
            if (col < 0 || col >= line.Length) return;
            int fit = Math.Min(count, line.Length - col);
            line.AsSpan(col, fit).Fill(new Cell(cell.Text, hlId));
            col += fit;
            if (fit < count) return;
        }
    }

    /// <summary>
    /// Applies one <c>grid_scroll</c> call: moves the region top..bottom,
    /// left..right up by <paramref name="count"/> rows (down when negative).
    /// The rows scrolled into view keep their old contents; nvim sends
    /// <c>grid_line</c> events for them.
    /// </summary>
    internal void Scroll(int top, int bottom, int left, int right, int count)
    {
        top = Math.Max(top, 0);
        bottom = Math.Min(bottom, Height);
        left = Math.Max(left, 0);
        right = Math.Min(right, Width);
        if (count == 0 || top >= bottom || left >= right) return;
        bool fullWidth = left == 0 && right == Width;

        void CopyRow(int source, int destination)
        {
            if (fullWidth)
            {
                // Share the array; the source row is either overwritten by a
                // later copy or still in place, so both must be copy-on-write.
                _rows[destination] = _rows[source];
                _shared[destination] = true;
                _shared[source] = true;
            }
            else
            {
                Array.Copy(_rows[source], left, Writable(destination), left, right - left);
            }
        }

        if (count > 0)
        {
            // Content moves up: walk down so each source is read before it is overwritten.
            for (int dst = top; dst + count < bottom; dst++) CopyRow(dst + count, dst);
        }
        else
        {
            for (int dst = bottom - 1; dst + count >= top; dst--) CopyRow(dst + count, dst);
        }
    }
}
