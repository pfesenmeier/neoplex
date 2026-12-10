import Foundation
import NeoplexCore

/// The window's chrome colors, worked out from nvim's background and the
/// window settings (M8). Numbers come from Rex, measured in
/// docs/design/rex.md.
///
/// The grid sits on a card in nvim's own background, with a frame around
/// it. In Glass the frame is a little lighter than a dark card (darker than
/// a light one) and the card has a dark hairline edge and a shadow. In
/// Classic the frame is a little darker than the card, the edge is a faint
/// light line, and there is no shadow.
public struct ChromePalette: Equatable, Sendable {
    public enum Style: String, CaseIterable, Sendable {
        case glass
        case classic

        public var title: String {
            switch self {
            case .glass: "Glass"
            case .classic: "Classic"
            }
        }
    }

    /// A color with an opacity, 0–1.
    public struct Color: Equatable, Sendable {
        public var rgb: RGBColor
        public var alpha: Double

        public init(_ rgb: RGBColor, alpha: Double = 1) {
            self.rgb = rgb
            self.alpha = alpha
        }
    }

    /// True when the chrome is dark.
    public var isDark: Bool
    /// Around the card.
    public var frame: RGBColor
    /// The card: nvim's default background.
    public var card: RGBColor
    /// The card's hairline edge.
    public var edge: Color
    /// The card's shadow, or nil for none.
    public var shadow: Color?
    /// The title in the card's header.
    public var title: Color

    /// - Parameters:
    ///   - background: nvim's default background.
    ///   - darkAppearance: whether the window's appearance is dark. Used
    ///     when `tinted` is false; a tinted chrome follows `background`.
    ///   - tinted: take the frame's color from nvim's background (Rex's
    ///     "Tint with theme") instead of a neutral gray.
    public init(background: RGBColor, darkAppearance: Bool, style: Style, tinted: Bool) {
        let dark = tinted ? Self.luminance(background) < 0.5 : darkAppearance
        isDark = dark
        card = background
        let base: RGBColor = tinted ? background : (dark ? 0x1E1E1E : 0xFFFFFF)
        switch style {
        case .glass:
            frame = dark ? Self.mix(base, 0xFFFFFF, 0.065) : Self.mix(base, 0x000000, 0.06)
            edge = Color(0x000000, alpha: dark ? 0.55 : 0.12)
            shadow = Color(0x000000, alpha: dark ? 0.5 : 0.15)
        case .classic:
            frame = dark ? Self.mix(base, 0x000000, 0.16) : Self.mix(base, 0x000000, 0.04)
            edge = dark ? Color(0xFFFFFF, alpha: 0.14) : Color(0x000000, alpha: 0.14)
            shadow = nil
        }
        title = dark ? Color(0xFFFFFF, alpha: 0.85) : Color(0x000000, alpha: 0.8)
    }

    /// Relative luminance, 0 for black to 1 for white (sRGB, roughly linearized).
    public static func luminance(_ color: RGBColor) -> Double {
        func channel(_ shift: RGBColor) -> Double {
            let c = Double((color >> shift) & 0xFF) / 255
            return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4)
        }
        let linear = 0.2126 * channel(16) + 0.7152 * channel(8) + 0.0722 * channel(0)
        // Back to a perceptual scale, so 0.5 is a middle gray.
        return linear <= 0.0031308 ? linear * 12.92 : 1.055 * pow(linear, 1 / 2.4) - 0.055
    }

    /// `a` moved a fraction `t` of the way to `b`, channel by channel.
    public static func mix(_ a: RGBColor, _ b: RGBColor, _ t: Double) -> RGBColor {
        func channel(_ shift: RGBColor) -> RGBColor {
            let x = Double((a >> shift) & 0xFF), y = Double((b >> shift) & 0xFF)
            return RGBColor((x + (y - x) * t).rounded()) << shift
        }
        return channel(16) | channel(8) | channel(0)
    }
}
