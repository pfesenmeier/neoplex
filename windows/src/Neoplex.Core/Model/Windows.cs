using Neoplex.Core.MsgPack;

namespace Neoplex.Core.Model;

public enum WindowKind { Split, Float, Message, External }

/// <summary>
/// Where a window's grid sits on grid 1, from <c>win_pos</c>,
/// <c>win_float_pos</c> or <c>msg_set_pos</c> (<c>ext_multigrid</c>).
/// </summary>
/// <param name="Row">Top row on grid 1. A float nvim didn't place is placed from its anchor by <see cref="UiModel.Origin"/>.</param>
/// <param name="CompIndex">Draw order among floats and the message grid; splits draw first.</param>
public sealed record WindowPlacement(
    int Grid,
    NvimHandle? Win,
    WindowKind Kind,
    int Row,
    int Col,
    int Width,
    int Height,
    bool Hidden = false,
    bool MouseEnabled = true,
    int ZIndex = 0,
    int CompIndex = 0)
{
    /// <summary>For a float nvim left for the UI to place: its anchor corner, grid and offset.</summary>
    public (string Anchor, int Grid, double Row, double Col)? Anchor { get; init; }
}

/// <summary>
/// What part of the buffer a window shows, from <c>win_viewport</c>, and
/// the rows at its edges that don't scroll (<c>win_viewport_margins</c>).
/// </summary>
public sealed record Viewport(int Topline, int Botline, int LineCount, int MarginTop = 0, int MarginBottom = 0);

/// <summary>A grid's place on screen in cells of grid 1, and the size it is drawn at.</summary>
public readonly record struct GridRect(int Grid, int Row, int Col, int Width, int Height)
{
    public bool Contains(int row, int col) => row >= Row && row < Row + Height && col >= Col && col < Col + Width;
}
