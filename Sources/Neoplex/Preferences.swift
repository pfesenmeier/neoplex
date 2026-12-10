import Foundation
import NeoplexCore
import NeoplexRender

/// User settings, kept in UserDefaults until the settings pane exists (M13).
enum Preferences {
    private static let optionAsMetaKey = "OptionAsMeta"
    private static let rendererKey = "Renderer"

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
}
