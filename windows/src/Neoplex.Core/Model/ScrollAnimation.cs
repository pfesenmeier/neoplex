namespace Neoplex.Core.Model;

/// <summary>
/// Pixel-smooth scrolling for one window grid (M9b, W9). When nvim reports
/// that the view scrolled (<c>win_viewport.scroll_delta</c>), the new grid
/// is drawn shifted back by that many rows and the shift springs to 0. The
/// rows the old frame showed that the new grid no longer has are kept, so
/// text slides out instead of disappearing.
/// </summary>
/// <remarks>
/// Positions are in rows of the grid's scrolling region (the grid minus its
/// margin rows), where 0 is the region's first row in the newest grid. A row
/// at position <c>v</c> is drawn at <c>v + Offset</c>. Rows 0 to Height-1
/// come from the grid; the rest from <see cref="Line"/>. At rest Offset is 0
/// and nothing is kept, so the frame is exactly the grid.
/// </remarks>
public sealed class ScrollAnimation
{
    /// <summary>How long a scroll takes to settle, about, in seconds.</summary>
    public const double Length = 0.3;

    private Dictionary<int, Cell[]> _lines = [];
    private double _velocity;

    /// <summary>Rows the content is drawn below where the grid has it; negative is above.</summary>
    public double Offset { get; private set; }
    /// <summary>The region's height in rows when the last scroll was taken.</summary>
    public int Height { get; private set; }
    public bool IsMoving => Offset != 0;

    /// <summary>A row outside the newest grid at position <paramref name="position"/>, or null for a blank.</summary>
    public Cell[]? Line(int position) => _lines.GetValueOrDefault(position);

    /// <summary>
    /// The view scrolled by <paramref name="delta"/> lines (down positive).
    /// <paramref name="previous"/> is the region as the old frame had it,
    /// which this keeps so it can slide out. A scroll of more than a screen
    /// animates one screen, as Neovide's far-lines setting does. With
    /// <paramref name="animate"/> false (Windows' animation effects are off)
    /// the view jumps.
    /// </summary>
    public void Scroll(int delta, IReadOnlyList<Cell[]> previous, bool animate)
    {
        int height = previous.Count;
        if (!animate || height == 0 || delta == 0)
        {
            if (!animate || height == 0) Stop();
            return;
        }
        // A region of another size can't line up with the old rows.
        if (height != Height) Stop();
        Height = height;

        int moved = Math.Clamp(delta, -height, height);
        var lines = new Dictionary<int, Cell[]>(_lines.Count + height);
        foreach (var (position, row) in _lines) lines[position - moved] = row;
        for (int i = 0; i < height; i++) lines[i - moved] = previous[i];
        // The newest grid covers 0..height-1 itself.
        for (int i = 0; i < height; i++) lines.Remove(i);
        _lines = lines;
        Offset = Math.Clamp(Offset + moved, -height, height);
        Prune();
    }

    /// <summary>Moves the animation on by <paramref name="seconds"/>. Returns true while it still moves.</summary>
    public bool Step(double seconds)
    {
        if (Offset == 0) return false;
        // A critically damped spring towards 0: no overshoot, about Length to settle.
        const double omega = 4 / Length;
        double t = Math.Clamp(seconds, 0, 0.1);
        double c = _velocity + omega * Offset;
        double decay = Math.Exp(-omega * t);
        Offset = (Offset + c * t) * decay;
        _velocity = (_velocity - omega * c * t) * decay;
        if (Math.Abs(Offset) < 0.01 && Math.Abs(_velocity) < 0.5)
        {
            Stop();
            return false;
        }
        Prune();
        return true;
    }

    /// <summary>Ends any animation: the frame is the grid again.</summary>
    public void Stop()
    {
        Offset = 0;
        _velocity = 0;
        _lines.Clear();
    }

    /// <summary>The positions on screen now: from the first row showing to one past the last.</summary>
    public (int First, int End) Visible() =>
        ((int)Math.Floor(-Offset), (int)Math.Ceiling(Height - Offset));

    // Drops kept rows that have slid out of view; the offset only shrinks from here.
    private void Prune()
    {
        int low = Math.Min(0, (int)Math.Floor(-Offset)) - 1;
        int high = Math.Max(Height, (int)Math.Ceiling(Height - Offset)) + 1;
        if (_lines.Keys.Any(k => k < low || k >= high))
            _lines = _lines.Where(kv => kv.Key >= low && kv.Key < high).ToDictionary();
    }
}
