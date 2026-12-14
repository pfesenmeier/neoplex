using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Neoplex.Core.Model;
using Neoplex.Core.Redraw;
using Windows.UI;

namespace Neoplex.App;

public readonly record struct CellMetrics(float CellWidth, float CellHeight, float Baseline, float UnderlineY, float Thickness);

/// <summary>
/// The first renderer (W2): draws the grids of a snapshot with Win2D, which is
/// Direct2D and DirectWrite underneath. Backgrounds are cell rects; text is
/// drawn in runs of plain ASCII with one highlight, and anything else one
/// cell at a time so wide and fallback glyphs stay on their cells.
/// </summary>
/// <remarks>
/// Fonts come from guifont: the first installed family sets the cell size,
/// later ones are tried in order for characters it lacks, then DirectWrite's
/// own fallback. Names are matched as family names only. Not yet: lookup
/// by full name, box drawing, ligatures, glyph caching, pixel snapping
/// beyond rects (W6, W7).
/// </remarks>
public sealed class GridRenderer : IDisposable
{
    /// <summary>Space around the grid, in DIPs.</summary>
    public const float Padding = 4;

    /// <summary>
    /// The font when guifont is empty: the first of these that is installed.
    /// DirectWrite takes one family name; a CSS-style list silently falls
    /// back to a proportional font.
    /// </summary>
    public static readonly string[] DefaultFamilies = ["Cascadia Mono", "Consolas", "Courier New"];

    /// <summary>The size when guifont gives none, in points, as hN counts them.</summary>
    public const double DefaultSize = 11;

    public CellMetrics Metrics { get; private set; } = new(8, 16, 12, 14, 1);

    /// <summary>The families in use, the cell font first.</summary>
    public IReadOnlyList<string> Families => _families;

    /// <summary>The guifont and linespace these fonts were built from.</summary>
    public (GuiFont Font, int Linespace) Source { get; private set; } = (GuiFont.Default, 0);

    /// <summary>Device pixels per DIP the metrics were snapped for: 1.25 at 125%.</summary>
    public float Scale { get; private set; } = 1;

    private List<string> _families = [];
    private List<CanvasFontFace?> _faces = [];
    /// <summary>Per family, the four styles: regular, bold, italic, bold italic.</summary>
    private List<CanvasTextFormat[]> _formats = [];
    /// <summary>Which family draws a character, by code point; -1 for DirectWrite's fallback.</summary>
    private readonly Dictionary<int, int> _fallback = [];
    /// <summary>How far text sits below the top of its cell: half of linespace.</summary>
    private float _textTop;
    /// <summary>Attributes and colors by highlight id, filled during one frame and cleared at the start of the next.</summary>
    private readonly Dictionary<int, (HighlightAttributes Attrs, Colors Colors)> _resolved = [];
    private readonly CanvasStrokeStyle _dotted = new() { DashStyle = CanvasDashStyle.Dot };
    private readonly CanvasStrokeStyle _dashed = new() { DashStyle = CanvasDashStyle.Dash };

    public void Dispose()
    {
        _dotted.Dispose();
        _dashed.Dispose();
    }

    /// <summary>
    /// Builds the fonts from guifont and linespace and measures the cell,
    /// with its height and baseline snapped to whole device pixels at
    /// <paramref name="scale"/>. Returns the guifont names that matched no
    /// installed family.
    /// </summary>
    public IReadOnlyList<string> Apply(CanvasDevice device, GuiFont guifont, int linespace, float scale)
    {
        Source = (guifont, linespace);
        Scale = scale;
        var installed = new HashSet<string>(CanvasTextFormat.GetSystemFontFamilies(), StringComparer.OrdinalIgnoreCase);
        var defaultFamily = DefaultFamilies.FirstOrDefault(installed.Contains) ?? "Consolas";
        var missing = new List<string>();
        var entries = new List<GuiFont.Entry>();
        foreach (var e in guifont.Entries)
        {
            // nvim's own default guifont on Windows ends in the generic "monospace".
            if (e.Name.Equals("monospace", StringComparison.OrdinalIgnoreCase)) entries.Add(e with { Name = defaultFamily });
            else if (installed.Contains(e.Name)) entries.Add(e);
            else missing.Add(e.Name);
        }
        if (entries.Count == 0) entries.Add(new GuiFont.Entry(defaultFamily));

        // One size for every family, so fallback glyphs line up with the cell.
        float size = (float)((guifont.Size ?? DefaultSize) * 96 / 72);
        var systemFonts = CanvasFontSet.GetSystemFontSet();
        _families = entries.Select(e => e.Name).ToList();
        _formats = entries.Select(e => Enumerable.Range(0, 4).Select(i => new CanvasTextFormat
        {
            FontFamily = e.Name,
            FontSize = size,
            FontWeight = (i & 1) != 0 || e.Bold ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
            FontStyle = (i & 2) != 0 || e.Italic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
            WordWrapping = CanvasWordWrapping.NoWrap,
            Options = CanvasDrawTextOptions.EnableColorFont,
        }).ToArray()).ToList();
        _faces = entries.Select(e =>
        {
            using var matches = systemFonts.GetMatchingFonts(e.Name, Microsoft.UI.Text.FontWeights.Normal,
                Windows.UI.Text.FontStretch.Normal, Windows.UI.Text.FontStyle.Normal);
            return matches.Fonts.Count > 0 ? matches.Fonts[0] : null;
        }).ToList();
        _fallback.Clear();

        // The advance of a long run, so rounding in one glyph doesn't add up across a row.
        const int n = 100;
        using var layout = new CanvasTextLayout(device, new string('M', n), _formats[0][0], 100000, 1000);
        var line = layout.LineMetrics[0];
        float width = (float)layout.LayoutBounds.Width / n;
        // linespace is extra room split above and below the text, as on the Mac.
        // Rows start on whole device pixels, so the height is snapped. The width
        // stays the font's advance so text runs match their cells; each column
        // edge is snapped instead (X).
        float height = MathF.Max(1 / scale, Snap(MathF.Ceiling(line.Height * scale) / scale + linespace));
        _textTop = Snap(MathF.Floor(linespace / 2f));
        float baseline = Snap(line.Baseline + _textTop);
        float thickness = MathF.Max(1, MathF.Round(scale)) / scale;
        Metrics = new CellMetrics(width, height, baseline, MathF.Min(height - thickness, Snap(baseline + 2)), thickness);
        return missing;
    }

    /// <summary>The format to draw a cell's text in: the first family that has its first character.</summary>
    private CanvasTextFormat FormatFor(string text, int style)
    {
        if (_formats.Count == 1 || text.Length == 0) return _formats[0][style];
        int cp = char.ConvertToUtf32(text, 0);
        if (!_fallback.TryGetValue(cp, out int index))
        {
            index = _faces.FindIndex(f => f?.HasCharacter((uint)cp) == true);
            _fallback[cp] = index;
        }
        return _formats[Math.Max(0, index)][style];
    }

    public static Color ToColor(uint rgb) => Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private readonly record struct Colors(Color Fg, Color Bg, Color Sp, bool DefaultBg);

    private static Colors Resolve(UiModel model, HighlightAttributes a)
    {
        var d = model.DefaultColors;
        uint fg = a.Foreground ?? d.Foreground;
        uint bg = a.Background ?? d.Background;
        bool defaultBg = a.Background is null;
        if (a.Reverse)
        {
            (fg, bg) = (bg, fg);
            defaultBg = false;
        }
        return new Colors(ToColor(fg), ToColor(bg), ToColor(a.Special ?? d.Special), defaultBg);
    }

    /// <summary>A highlight's attributes and colors, resolved once per frame.</summary>
    private (HighlightAttributes Attrs, Colors Colors) Lookup(UiModel model, int hl)
    {
        if (!_resolved.TryGetValue(hl, out var r))
        {
            var attrs = model.Attributes(hl);
            r = (attrs, Resolve(model, attrs));
            _resolved[hl] = r;
        }
        return r;
    }

    /// <summary>A run of cells that are each one plain ASCII character, as one string.</summary>
    private static string AsciiRun(Cell[] row, int start, int length) =>
        string.Create(length, (row, start), static (dst, s) =>
        {
            for (int i = 0; i < dst.Length; i++) dst[i] = s.row[s.start + i].Text[0];
        });

    private static bool IsPlainAscii(string text) => text.Length == 1 && text[0] is >= ' ' and <= '~';

    /// <summary>A length in DIPs, rounded to whole device pixels.</summary>
    private float Snap(float dips) => MathF.Round(dips * Scale) / Scale;

    /// <summary>Left edge of a column, snapped to device pixels so neighbouring fills don't leave seams.</summary>
    private float X(int col) => Snap(Padding + col * Metrics.CellWidth);

    /// <summary>Top edge of a row. The height is whole device pixels, so only the padding needs snapping.</summary>
    private float Y(int row) => Snap(Padding) + row * Metrics.CellHeight;

    /// <summary>Top edge of a row part way through a scroll, snapped to device pixels.</summary>
    private float Y(double row) => Snap(Snap(Padding) + (float)(row * Metrics.CellHeight));

    /// <summary>
    /// Draws a snapshot: grid 1, then each window's grid where nvim placed it
    /// (ext_multigrid), floats last, then the cursor. A window that is
    /// scrolling is drawn from <paramref name="scrolls"/>.
    /// </summary>
    /// <param name="cursorOn">False during a blink's off phase.</param>
    public void Draw(CanvasDrawingSession ds, UiModel model, bool focused, bool cursorOn,
        IReadOnlyDictionary<int, ScrollAnimation>? scrolls = null)
    {
        var background = ToColor(model.DefaultColors.Background);
        ds.Clear(background);
        if (!model.Grids.ContainsKey(1)) return;
        ds.TextAntialiasing = CanvasTextAntialiasing.ClearType;
        _resolved.Clear();

        foreach (var rect in model.DrawOrder())
        {
            var grid = model.Grids[rect.Grid];
            // A window covers whatever grid 1 has under it.
            if (rect.Grid != 1) ds.FillRectangle(X(rect.Col), Y(rect.Row), X(rect.Col + rect.Width) - X(rect.Col), rect.Height * Metrics.CellHeight, background);
            var scroll = scrolls?.GetValueOrDefault(rect.Grid);
            var (top, bottom) = model.ScrollRegion(rect.Grid);
            if (scroll is not { IsMoving: true } || scroll.Height != bottom - top)
            {
                for (int r = 0; r < grid.Height; r++) DrawRow(ds, model, grid.Rows[r], rect.Col, Y(rect.Row + r));
                continue;
            }

            // The margins (a winbar, a border) stay put; the rows between them slide.
            for (int r = 0; r < top; r++) DrawRow(ds, model, grid.Rows[r], rect.Col, Y(rect.Row + r));
            for (int r = bottom; r < grid.Height; r++) DrawRow(ds, model, grid.Rows[r], rect.Col, Y(rect.Row + r));
            float x0 = X(rect.Col), y0 = Y(rect.Row + top);
            var clip = new Windows.Foundation.Rect(x0, y0, X(rect.Col + rect.Width) - x0, (bottom - top) * Metrics.CellHeight);
            using (ds.CreateLayer(1f, clip))
            {
                var (first, end) = scroll.Visible();
                for (int v = first; v < end; v++)
                {
                    var row = v >= 0 && v < bottom - top ? grid.Rows[top + v] : scroll.Line(v);
                    if (row is not null) DrawRow(ds, model, row, rect.Col, Y(rect.Row + top + v + scroll.Offset));
                }
            }
        }

        // No cursor while nvim is busy, as in the TUI. An unfocused window shows a hollow box that doesn't blink.
        if (!model.Busy && (cursorOn || !focused)) DrawCursor(ds, model, focused, scrolls);
    }

    /// <summary>One row of cells: backgrounds, then text and decorations. <paramref name="col"/> is its first column on grid 1.</summary>
    private void DrawRow(CanvasDrawingSession ds, UiModel model, Cell[] row, int col, float y)
    {
        var m = Metrics;
        float X(int c) => this.X(col + c);

        // Backgrounds, in runs of one highlight.
        for (int c = 0; c < row.Length;)
        {
            int start = c, hl = row[c].HlId;
            while (c < row.Length && row[c].HlId == hl) c++;
            var colors = Lookup(model, hl).Colors;
            if (!colors.DefaultBg) ds.FillRectangle(X(start), y, X(c) - X(start), m.CellHeight, colors.Bg);
        }

        // Text and decorations.
        for (int c = 0; c < row.Length;)
        {
            int start = c, hl = row[c].HlId;
            var (attrs, colors) = Lookup(model, hl);
            int style = (attrs.Bold ? 1 : 0) | (attrs.Italic ? 2 : 0);

            if (IsPlainAscii(row[c].Text))
            {
                while (c < row.Length && row[c].HlId == hl && IsPlainAscii(row[c].Text)) c++;
                var text = AsciiRun(row, start, c - start);
                if (!string.IsNullOrWhiteSpace(text)) ds.DrawText(text, X(start), y + _textTop, colors.Fg, _formats[0][style]);
            }
            else
            {
                c++;
                // A wide character's right half is "", drawn as part of the left.
                while (c < row.Length && row[c].Text.Length == 0) c++;
                if (row[start].Text.Length > 0) ds.DrawText(row[start].Text, X(start), y + _textTop, colors.Fg, FormatFor(row[start].Text, style));
            }
            DrawDecorations(ds, attrs, colors, X(start), X(c), y);
        }
    }

    private void DrawDecorations(CanvasDrawingSession ds, HighlightAttributes a, Colors colors, float x0, float x1, float y)
    {
        var m = Metrics;
        if (a.Strikethrough)
        {
            float sy = y + m.Baseline * 0.65f;
            ds.DrawLine(x0, sy, x1, sy, colors.Fg, m.Thickness);
        }
        if (a.Underline is not UnderlineStyle u) return;
        var color = a.Special is null ? colors.Fg : colors.Sp;
        float uy = y + m.UnderlineY;
        switch (u)
        {
            case UnderlineStyle.Underline:
                ds.DrawLine(x0, uy, x1, uy, color, m.Thickness);
                break;
            case UnderlineStyle.Underdouble:
                ds.DrawLine(x0, uy - 2 * m.Thickness, x1, uy - 2 * m.Thickness, color, m.Thickness);
                ds.DrawLine(x0, uy, x1, uy, color, m.Thickness);
                break;
            case UnderlineStyle.Underdotted:
            case UnderlineStyle.Underdashed:
                ds.DrawLine(x0, uy, x1, uy, color, m.Thickness, u == UnderlineStyle.Underdotted ? _dotted : _dashed);
                break;
            case UnderlineStyle.Undercurl:
                using (var builder = new CanvasPathBuilder(ds))
                {
                    const float step = 2f;
                    builder.BeginFigure(x0, uy);
                    bool up = true;
                    for (float x = x0 + step; x <= x1 + 0.01f; x += step, up = !up)
                        builder.AddLine(x, uy + (up ? -1.5f : 0.5f));
                    builder.EndFigure(CanvasFigureLoop.Open);
                    using var geometry = CanvasGeometry.CreatePath(builder);
                    ds.DrawGeometry(geometry, color, m.Thickness);
                }
                break;
        }
    }

    private void DrawCursor(CanvasDrawingSession ds, UiModel model, bool focused, IReadOnlyDictionary<int, ScrollAnimation>? scrolls)
    {
        var cursor = model.Cursor;
        if (!model.Grids.TryGetValue(cursor.Grid, out var grid) || model.Origin(cursor.Grid) is not { } origin) return;
        if (cursor.Row < 0 || cursor.Row >= grid.Height || cursor.Col < 0 || cursor.Col >= grid.Width) return;
        var m = Metrics;
        // The cursor rides along with the text of a window that is scrolling.
        double slide = 0;
        var (top, bottom) = model.ScrollRegion(cursor.Grid);
        if (scrolls?.GetValueOrDefault(cursor.Grid) is { IsMoving: true } scroll && cursor.Row >= top && cursor.Row < bottom)
            slide = scroll.Offset;
        var cell = grid[cursor.Row, cursor.Col];
        var cellAttrs = model.Attributes(cell.HlId);
        var cellColors = Resolve(model, cellAttrs);
        var style = model.CursorStyle;

        // attr_id 0 means "reverse the cell".
        Color cursorColor = cellColors.Fg, textColor = cellColors.Bg;
        if (style.AttrId != 0)
        {
            // A Cursor highlight: its background is the cursor, its foreground the text on it.
            var a = model.Attributes(style.AttrId);
            uint? fill = a.Reverse ? a.Foreground : a.Background;
            uint? ink = a.Reverse ? a.Background : a.Foreground;
            if (fill is uint f) cursorColor = ToColor(f);
            if (ink is uint i) textColor = ToColor(i);
        }

        int width = cursor.Col + 1 < grid.Width && grid[cursor.Row, cursor.Col + 1].Text.Length == 0 ? 2 : 1;
        float x0 = X(origin.Col + cursor.Col), x1 = X(origin.Col + cursor.Col + width), y = Y(origin.Row + cursor.Row + slide);

        if (!focused)
        {
            float t = m.Thickness;
            ds.DrawRectangle(x0 + t / 2, y + t / 2, x1 - x0 - t, m.CellHeight - t, cursorColor, t);
            return;
        }
        switch (style.Shape)
        {
            case CursorShape.Vertical:
                ds.FillRectangle(x0, y, MathF.Max(m.Thickness, Snap(m.CellWidth * style.CellPercentage / 100f)), m.CellHeight, cursorColor);
                break;
            case CursorShape.Horizontal:
                float h = MathF.Max(m.Thickness, Snap(m.CellHeight * style.CellPercentage / 100f));
                ds.FillRectangle(x0, y + m.CellHeight - h, x1 - x0, h, cursorColor);
                break;
            default:
                ds.FillRectangle(x0, y, x1 - x0, m.CellHeight, cursorColor);
                if (cell.Text.Length > 0 && cell.Text != " ")
                    ds.DrawText(cell.Text, x0, y + _textTop, textColor, FormatFor(cell.Text, (cellAttrs.Bold ? 1 : 0) | (cellAttrs.Italic ? 2 : 0)));
                break;
        }
    }
}
