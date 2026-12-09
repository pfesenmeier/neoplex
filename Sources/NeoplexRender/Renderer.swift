import CoreGraphics
import CoreText
import NeoplexCore

/// Draws a frozen model snapshot.
///
/// CoreText is the first backend. The Metal backend (M7) implements the
/// same protocol, so the view hosting it doesn't change.
public protocol Renderer: AnyObject {
    /// The size of one grid cell in points. The grid decides positions;
    /// the renderer only scales them by this.
    var cellSize: CGSize { get }

    /// The regular face, for text the view draws itself (IME marked text).
    var font: CTFont { get }

    /// Draws grid 1 of `snapshot` into `context`, whose origin is the
    /// bottom-left of an area `size` points large. The grid is anchored at
    /// the top-left; any space left over is filled with the default background.
    func draw(_ snapshot: Model, in context: CGContext, size: CGSize)
}

/// Turns highlight attributes into final colors, the way nvim's TUI does.
public struct ResolvedColors: Equatable {
    public var foreground: RGBColor
    public var background: RGBColor
    /// The underline and undercurl color.
    public var special: RGBColor

    public init(_ attributes: HighlightAttributes, defaults: Model.DefaultColors, reversed: Bool = false) {
        var fg = attributes.foreground ?? defaults.foreground
        var bg = attributes.background ?? defaults.background
        if attributes.reverse != reversed { swap(&fg, &bg) }
        foreground = fg
        background = bg
        // Without an explicit `special`, lines use the text color, as in the TUI.
        special = attributes.special ?? fg
    }
}

extension CGColor {
    public static func rgb(_ color: RGBColor) -> CGColor {
        CGColor(
            srgbRed: CGFloat((color >> 16) & 0xFF) / 255,
            green: CGFloat((color >> 8) & 0xFF) / 255,
            blue: CGFloat(color & 0xFF) / 255,
            alpha: 1)
    }
}
