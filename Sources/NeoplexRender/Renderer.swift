import CoreGraphics
import CoreText
import NeoplexCore

/// Draws a frozen model snapshot.
///
/// CoreText is the reference backend. Metal (M7) draws the same frames on
/// the GPU; it can also draw into a CGContext, through an offscreen texture,
/// which is how the two are compared.
public protocol Renderer: AnyObject {
    /// The size of one grid cell in points. The grid decides positions;
    /// the renderer only scales them by this.
    var cellSize: CGSize { get }

    /// The regular face, for text the view draws itself (IME marked text).
    var font: CTFont { get }

    /// How opaque the default background is drawn, 0–1. Below 1 when the
    /// window is translucent.
    var backgroundAlpha: CGFloat { get set }

    /// Draws grid 1 of `snapshot` into `context`, whose origin is the
    /// bottom-left of an area `size` points large. The grid is anchored at
    /// the top-left; any space left over is filled with the default background.
    ///
    /// The cursor is drawn in the current mode's style, unless nvim is busy.
    /// `cursor` says how opaque it is and where, so the view can blink,
    /// fade and move it.
    func draw(_ snapshot: Model, in context: CGContext, size: CGSize, cursor: CursorDrawing)
}

extension Renderer {
    public func draw(_ snapshot: Model, in context: CGContext, size: CGSize) {
        draw(snapshot, in: context, size: size, cursor: .visible)
    }

    public func draw(_ snapshot: Model, in context: CGContext, size: CGSize, cursorVisible: Bool) {
        draw(snapshot, in: context, size: size, cursor: cursorVisible ? .visible : .hidden)
    }

    /// How many whole cells fit in an area `size` points large. At least one
    /// of each, so nvim is never asked for an empty grid.
    public func gridSize(fitting size: CGSize) -> (columns: Int, rows: Int) {
        (max(1, Int((size.width / cellSize.width).rounded(.down))),
         max(1, Int((size.height / cellSize.height).rounded(.down))))
    }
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

/// Which backend draws the grid.
public enum RendererKind: String, CaseIterable, Sendable {
    case metal
    case coreText = "coretext"

    public var title: String {
        switch self {
        case .metal: "Metal"
        case .coreText: "CoreText"
        }
    }

    /// A renderer of this kind, or a CoreText one when Metal is unavailable.
    public func make(fonts: FontSet) -> Renderer {
        switch self {
        case .metal: MetalRenderer(fonts: fonts) ?? CoreTextRenderer(fonts: fonts)
        case .coreText: CoreTextRenderer(fonts: fonts)
        }
    }
}
