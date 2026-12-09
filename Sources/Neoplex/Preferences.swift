import Foundation
import NeoplexCore

/// User settings, kept in UserDefaults until the settings pane exists (M13).
enum Preferences {
    private static let optionAsMetaKey = "OptionAsMeta"

    /// Which Option keys send `<M-…>`. Off by default, like Terminal, so
    /// Option still types special characters and dead keys.
    static var optionAsMeta: OptionAsMeta {
        get { UserDefaults.standard.string(forKey: optionAsMetaKey).flatMap(OptionAsMeta.init) ?? .none }
        set { UserDefaults.standard.set(newValue.rawValue, forKey: optionAsMetaKey) }
    }
}
