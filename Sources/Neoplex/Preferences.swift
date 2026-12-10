import AppKit
import NeoplexCore
import NeoplexRender

/// User settings, kept in UserDefaults until the settings pane exists (M13).
enum Preferences {
    private static let optionAsMetaKey = "OptionAsMeta"
    private static let rendererKey = "Renderer"
    private static let colorSchemeKey = "ColorScheme"
    private static let interfaceStyleKey = "InterfaceStyle"
    private static let tintWithThemeKey = "TintWithTheme"
    private static let animationStyleKey = "AnimationStyle"
    private static let windowOpacityKey = "WindowOpacity"
    private static let windowBlurKey = "WindowBlur"

    /// The backend that draws the grid. Metal unless set otherwise; CoreText
    /// stays as the reference to compare against.
    static var renderer: RendererKind {
        get { UserDefaults.standard.string(forKey: rendererKey).flatMap(RendererKind.init) ?? .metal }
        set { UserDefaults.standard.set(newValue.rawValue, forKey: rendererKey) }
    }

    /// Which Option keys send `<M-…>`. Off by default, like Terminal, so
    /// Option still types special characters and dead keys.
    static var optionAsMeta: OptionAsMeta {
        get { UserDefaults.standard.string(forKey: optionAsMetaKey).flatMap(OptionAsMeta.init) ?? .none }
        set { UserDefaults.standard.set(newValue.rawValue, forKey: optionAsMetaKey) }
    }

    // MARK: Window chrome (M8)

    /// Light or dark window chrome, or the system's choice.
    static var colorScheme: ColorScheme {
        get { UserDefaults.standard.string(forKey: colorSchemeKey).flatMap(ColorScheme.init) ?? .auto }
        set { UserDefaults.standard.set(newValue.rawValue, forKey: colorSchemeKey) }
    }

    /// Glass or Classic, as in Rex. Glass by default.
    static var interfaceStyle: ChromePalette.Style {
        get { UserDefaults.standard.string(forKey: interfaceStyleKey).flatMap(ChromePalette.Style.init) ?? .glass }
        set { UserDefaults.standard.set(newValue.rawValue, forKey: interfaceStyleKey) }
    }

    /// Whether the chrome takes its colors from nvim's colorscheme. On by default.
    static var tintWithTheme: Bool {
        get { UserDefaults.standard.object(forKey: tintWithThemeKey) as? Bool ?? true }
        set { UserDefaults.standard.set(newValue, forKey: tintWithThemeKey) }
    }

    /// The animation style chosen, whatever Reduce Motion says. Snappy by default.
    static var animationStyle: AnimationStyle {
        get { UserDefaults.standard.string(forKey: animationStyleKey).flatMap(AnimationStyle.init) ?? .snappy }
        set { UserDefaults.standard.set(newValue.rawValue, forKey: animationStyleKey) }
    }

    /// The style animations actually use: off while Reduce Motion is on.
    static var effectiveAnimationStyle: AnimationStyle {
        NSWorkspace.shared.accessibilityDisplayShouldReduceMotion ? .off : animationStyle
    }

    /// How opaque the window's backgrounds are, 0.3–1. Text stays opaque.
    static var windowOpacity: Double {
        get {
            let value = UserDefaults.standard.object(forKey: windowOpacityKey) as? Double ?? 1
            return min(1, max(0.3, value))
        }
        set { UserDefaults.standard.set(newValue, forKey: windowOpacityKey) }
    }

    /// Whether a translucent window blurs the desktop behind it. On by default.
    static var windowBlur: Bool {
        get { UserDefaults.standard.object(forKey: windowBlurKey) as? Bool ?? true }
        set { UserDefaults.standard.set(newValue, forKey: windowBlurKey) }
    }
}

/// The window's appearance setting.
enum ColorScheme: String, CaseIterable {
    case auto
    case light
    case dark

    var title: String {
        switch self {
        case .auto: "Auto"
        case .light: "Light"
        case .dark: "Dark"
        }
    }

    /// The appearance to give the window; nil follows the system.
    var appearance: NSAppearance? {
        switch self {
        case .auto: nil
        case .light: NSAppearance(named: .aqua)
        case .dark: NSAppearance(named: .darkAqua)
        }
    }
}
