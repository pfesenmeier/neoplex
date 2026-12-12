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
/// The first renderer (W2): draws grid 1 of a snapshot with Win2D, which is
/// Direct2D and DirectWrite underneath. Backgrounds are cell rects; text is
/// drawn in runs of plain ASCII with one highlight, and anything else one
/// cell at a time so wide and fallback glyphs stay on their cells.
/// </summary>
/// <remarks>
/// Not yet: guifont, linespace, box drawing, ligatures, glyph caching, pixel
/// snapping beyond rects (W6, W7).
/// </remarks>
public sealed class GridRenderer
{
    /// <summary>Space around the grid, in DIPs.</summary>
    public const float Padding = 4;

    /// <summary>
    /// The first of these that is installed. DirectWrite takes one family
    /// name; a CSS-style list silently falls back to a proportional font.
    /// guifont replaces this in W6.
    /// </summary>
    public static readonly string[] PreferredFamilies = ["Cascadia Mono", "Consolas", "Courier New"];

    public string FontFamily { get; set; } = PickFamily();

    private static string PickFamily()
    {
        var installed = new HashSet<string>(CanvasTextFormat.GetSystemFontFamilies(), StringComparer.OrdinalIgnoreCase);
        return PreferredFamilies.FirstOrDefault(installed.Contains) ?? "Consolas";
    }
    /// <summary>In DIPs: 11pt.</summary>
    public float FontSize { get; set; } = 11f * 96 / 72;

    public CellMetrics Metrics { get; private set; } = new(8, 16, 12, 14, 1);

    private readonly CanvasTextFormat[] _formats = new CanvasTextFormat[4];

    /// <summary>Measures the font and builds the four text formats.</summary>
    public void UpdateMetrics(CanvasDevice device)
    {
        for (int i = 0; i < 4; i++)
        {
            _formats[i] = new CanvasTextFormat
            {
                FontFamily = FontFamily,
                FontSize = FontSize,
                FontWeight = (i & 1) != 0 ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
                FontStyle = (i & 2) != 0 ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
                WordWrapping = CanvasWordWrapping.NoWrap,
                Options = CanvasDrawTextOptions.EnableColorFont,
            };
        }
        // The advance of a long run, so rounding in one glyph doesn't add up across a row.
        const int n = 100;
        using var layout = new CanvasTextLayout(device, new string('M', n), _formats[0], 100000, 1000);
        var line = layout.LineMetrics[0];
        float width = (float)layout.LayoutBounds.Width / n;
        float height = MathF.Ceiling(line.Height);
        Metrics = new CellMetrics(width, height, line.Baseline, MathF.Min(height - 1, line.Baseline + 2), 1);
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

    private static bool IsPlainAscii(string text) => text.Length == 1 && text[0] is >= ' ' and <= '~';

    /// <summary>Left edge of a column, snapped to the pixel grid so neighbouring fills don't leave seams.</summary>
    private float X(int col) => Padding + MathF.Round(col * Metrics.CellWidth);

    public void Draw(CanvasDrawingSession ds, UiModel model, bool focused)
    {
        ds.Clear(ToColor(model.DefaultColors.Background));
        if (!model.Grids.TryGetValue(1, out var grid)) return;
        ds.TextAntialiasing = CanvasTextAntialiasing.ClearType;
        var m = Metrics;

        for (int r = 0; r < grid.Height; r++)
        {
            var row = grid.Rows[r];
            float y = Padding + r * m.CellHeight;

            // Backgrounds, in runs of one highlight.
            for (int c = 0; c < row.Length;)
            {
                int start = c, hl = row[c].HlId;
                while (c < row.Length && row[c].HlId == hl) c++;
                var colors = Resolve(model, model.Attributes(hl));
                if (!colors.DefaultBg) ds.FillRectangle(X(start), y, X(c) - X(start), m.CellHeight, colors.Bg);
            }

            // Text and decorations.
            for (int c = 0; c < row.Length;)
            {
                int start = c, hl = row[c].HlId;
                var attrs = model.Attributes(hl);
                var colors = Resolve(model, attrs);
                var format = _formats[(attrs.Bold ? 1 : 0) | (attrs.Italic ? 2 : 0)];

                if (IsPlainAscii(row[c].Text))
                {
                    while (c < row.Length && row[c].HlId == hl && IsPlainAscii(row[c].Text)) c++;
                    var text = string.Concat(row.AsSpan(start, c - start).ToArray().Select(x => x.Text));
                    if (!string.IsNullOrWhiteSpace(text)) ds.DrawText(text, X(start), y, colors.Fg, format);
                }
                else
                {
                    c++;
                    // A wide character's right half is "", drawn as part of the left.
                    while (c < row.Length && row[c].Text.Length == 0) c++;
                    if (row[start].Text.Length > 0) ds.DrawText(row[start].Text, X(start), y, colors.Fg, format);
                }
                DrawDecorations(ds, attrs, colors, X(start), X(c), y);
            }
        }

        DrawCursor(ds, model, grid, focused);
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
                ds.DrawLine(x0, uy - 1.5f, x1, uy - 1.5f, color, m.Thickness);
                ds.DrawLine(x0, uy + 0.5f, x1, uy + 0.5f, color, m.Thickness);
                break;
            case UnderlineStyle.Underdotted:
            case UnderlineStyle.Underdashed:
                var style = new CanvasStrokeStyle { DashStyle = u == UnderlineStyle.Underdotted ? CanvasDashStyle.Dot : CanvasDashStyle.Dash };
                ds.DrawLine(x0, uy, x1, uy, color, m.Thickness, style);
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

    private void DrawCursor(CanvasDrawingSession ds, UiModel model, Grid grid, bool focused)
    {
        var cursor = model.Cursor;
        if (cursor.Grid != 1 || cursor.Row < 0 || cursor.Row >= grid.Height || cursor.Col < 0 || cursor.Col >= grid.Width) return;
        var m = Metrics;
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
        float x0 = X(cursor.Col), x1 = X(cursor.Col + width), y = Padding + cursor.Row * m.CellHeight;

        if (!focused)
        {
            ds.DrawRectangle(x0 + 0.5f, y + 0.5f, x1 - x0 - 1, m.CellHeight - 1, cursorColor, 1);
            return;
        }
        switch (style.Shape)
        {
            case CursorShape.Vertical:
                ds.FillRectangle(x0, y, MathF.Max(1, MathF.Round(m.CellWidth * style.CellPercentage / 100f)), m.CellHeight, cursorColor);
                break;
            case CursorShape.Horizontal:
                float h = MathF.Max(1, MathF.Round(m.CellHeight * style.CellPercentage / 100f));
                ds.FillRectangle(x0, y + m.CellHeight - h, x1 - x0, h, cursorColor);
                break;
            default:
                ds.FillRectangle(x0, y, x1 - x0, m.CellHeight, cursorColor);
                if (cell.Text.Length > 0 && cell.Text != " ")
                    ds.DrawText(cell.Text, x0, y, textColor, _formats[(cellAttrs.Bold ? 1 : 0) | (cellAttrs.Italic ? 2 : 0)]);
                break;
        }
    }
}
