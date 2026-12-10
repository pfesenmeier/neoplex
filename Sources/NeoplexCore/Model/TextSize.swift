/// What ⌘+, ⌘− and ⌘0 do to `guifont`.
///
/// The keys set `guifont` in nvim, and the fonts change when nvim sends the
/// value back. Only the newest snapshot gets drawn, so some of those echoes
/// are never seen: two quick presses can show up as one change, or as none.
/// Matching echoes off a queue one by one would then leave entries behind.
/// Instead, every value sent since the user last set `guifont` counts as
/// ours whenever it comes back.
public struct TextSize: Sendable {
    public enum Change: Sendable {
        case bigger, smaller, reset
    }

    public static let minimumSize = 6.0

    /// The size ⌘0 goes back to: the one the user's own `guifont` gave.
    public private(set) var baseSize: Double
    private let defaultSize: Double
    /// Values sent since the user last set `guifont`.
    private var sent: Set<String> = []
    /// The newest of them. The next press starts from it, so quick presses
    /// add up even before nvim has answered.
    private var lastSent: String?

    /// - Parameter defaultSize: the size used when `guifont` gives none.
    public init(defaultSize: Double) {
        self.defaultSize = defaultSize
        baseSize = defaultSize
    }

    /// Call when nvim's `guifont` changes. Returns true when the user changed
    /// it (`:set guifont=…`, a config), false when it is one of ours coming back.
    @discardableResult
    public mutating func guifontChanged(to value: String) -> Bool {
        guard !sent.contains(value) else { return false }
        baseSize = GuiFont(parsing: value).size ?? defaultSize
        sent = []
        lastSent = nil
        return true
    }

    /// The `guifont` value to set for `change`, or nil when the size would
    /// stay the same.
    ///
    /// - Parameters:
    ///   - current: `guifont` as nvim last sent it.
    ///   - inUse: the font actually drawn. Used when `current` names no font,
    ///     or (`noneFound`) only fonts that aren't installed.
    public mutating func value(for change: Change, current: String, inUse: GuiFont, noneFound: Bool) -> String? {
        var guifont = GuiFont(parsing: lastSent ?? current)
        if guifont.entries.isEmpty || (lastSent == nil && noneFound) { guifont = inUse }
        let size = guifont.size ?? defaultSize
        let next: Double
        switch change {
        case .bigger: next = size.rounded(.down) + 1
        case .smaller: next = max(Self.minimumSize, size.rounded(.up) - 1)
        case .reset: next = baseSize
        }
        guard next != size else { return nil }
        let value = guifont.withSize(next).optionValue
        sent.insert(value)
        lastSent = value
        return value
    }
}
