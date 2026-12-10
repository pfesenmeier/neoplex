/// A key press, described without AppKit so the translation can be tested
/// anywhere. The app fills it in from an `NSEvent`.
public struct KeyPress: Sendable, Equatable {
    public struct Modifiers: OptionSet, Sendable, Hashable {
        public let rawValue: UInt8
        public init(rawValue: UInt8) { self.rawValue = rawValue }

        public static let shift = Modifiers(rawValue: 1 << 0)
        public static let control = Modifiers(rawValue: 1 << 1)
        public static let leftOption = Modifiers(rawValue: 1 << 2)
        public static let rightOption = Modifiers(rawValue: 1 << 3)
        public static let command = Modifiers(rawValue: 1 << 4)
        public static let option: Modifiers = [.leftOption, .rightOption]
    }

    /// The hardware key code (`kVK_*`).
    public var keyCode: UInt16
    public var modifiers: Modifiers
    /// What the key types on the current layout with no modifiers.
    public var characters: String
    /// What the key types on the current layout with only Shift applied
    /// (the same as `characters` when Shift is up).
    public var shiftedCharacters: String
    /// The same two strings on an ASCII-capable layout. Used when the
    /// current layout types something that isn't ASCII (Russian, Greek, …),
    /// so `<C-…>` chords still work.
    public var asciiCharacters: String?
    public var asciiShiftedCharacters: String?

    public init(keyCode: UInt16, modifiers: Modifiers = [], characters: String, shiftedCharacters: String? = nil,
                asciiCharacters: String? = nil, asciiShiftedCharacters: String? = nil) {
        self.keyCode = keyCode
        self.modifiers = modifiers
        self.characters = characters
        self.shiftedCharacters = shiftedCharacters ?? characters
        self.asciiCharacters = asciiCharacters
        self.asciiShiftedCharacters = asciiShiftedCharacters ?? asciiCharacters
    }
}

/// Which Option keys act as Meta (`<M-…>`) instead of typing special characters.
public enum OptionAsMeta: String, CaseIterable, Sendable {
    case none, left, right, both
}

/// What to do with a key press.
public enum KeyAction: Sendable, Equatable {
    /// Send these keys to nvim with `nvim_input`.
    case input(String)
    /// Hand the event to the text input system. It may type text, start a
    /// dead key or IME composition, or do nothing.
    case text
    /// One of the Cmd shortcuts the app keeps (open-questions.md #5). Leave
    /// it to the menu; nvim never sees it.
    case appShortcut
}

/// Turns key presses into `nvim_input` notation.
public struct KeyTranslator: Sendable {
    public var optionAsMeta: OptionAsMeta

    public init(optionAsMeta: OptionAsMeta = .none) {
        self.optionAsMeta = optionAsMeta
    }

    /// Cmd + one of these keys stays with the app: ⌘Q ⌘W ⌘N ⌘H ⌘M ⌘, ⌘`,
    /// and the text size keys ⌘+ (⌘= on US keyboards), ⌘− and ⌘0.
    public static let appShortcutKeys: Set<String> = ["q", "w", "n", "h", "m", ",", "`", "=", "+", "-", "0"]
    /// Cmd+Shift + one of these keys also stays with the app: ⇧⌘O opens the
    /// server switcher. Plain ⌘O still goes to nvim.
    public static let appShiftShortcutKeys: Set<String> = ["o"]

    public func translate(_ press: KeyPress) -> KeyAction {
        let mods = press.modifiers
        let metaOption = (mods.contains(.leftOption) && (optionAsMeta == .left || optionAsMeta == .both))
            || (mods.contains(.rightOption) && (optionAsMeta == .right || optionAsMeta == .both))
        // With Control or Command down there is no text to compose, so any
        // Option means Meta.
        let chord = mods.contains(.control) || mods.contains(.command)

        if let name = Self.specialKeys[press.keyCode] {
            var prefix = ""
            if mods.contains(.control) { prefix += "C-" }
            if !mods.isDisjoint(with: .option) { prefix += "M-" }
            if mods.contains(.command) { prefix += "D-" }
            if mods.contains(.shift) { prefix += "S-" }
            return .input("<\(prefix)\(name)>")
        }

        guard let (plain, shifted) = baseCharacters(press) else {
            // A key with nothing printable behind it; let the input system decide.
            return mods.contains(.command) ? .appShortcut : .text
        }

        if mods.contains(.command), !mods.contains(.control), Self.appShortcutKeys.contains(plain.lowercased()) {
            return .appShortcut
        }
        if mods.contains(.command), mods.contains(.shift), mods.isDisjoint(with: [.control, .option]),
           Self.appShiftShortcutKeys.contains(plain.lowercased()) {
            return .appShortcut
        }
        guard chord || metaOption else { return .text }

        var prefix = ""
        if mods.contains(.control) { prefix += "C-" }
        if metaOption || (chord && !mods.isDisjoint(with: .option)) { prefix += "M-" }
        if mods.contains(.command) { prefix += "D-" }

        let key: String
        if mods.contains(.shift), plain.count == 1, plain.first!.isLetter {
            // nvim folds <M-S-j> into <M-J> but keeps <C-S-a> apart from <C-a>.
            prefix += "S-"
            key = plain.lowercased()
        } else {
            // Shift already picked the character (Shift-2 is "@"), so it isn't repeated.
            key = mods.contains(.shift) ? shifted : plain
        }
        return .input("<\(prefix)\(Self.keyName(key))>")
    }

    /// Escapes typed text for `nvim_input`, where only "<" is special.
    public static func escape(_ text: String) -> String {
        text.replacingOccurrences(of: "<", with: "<lt>")
    }

    /// The name of a character inside `<…>`.
    static func keyName(_ key: String) -> String {
        switch key {
        case " ": return "Space"
        case "<": return "lt"
        case "\\": return "Bslash"
        case "|": return "Bar"
        default: return key
        }
    }

    /// The unshifted and shifted character of the key, from the current
    /// layout when it types printable ASCII, otherwise from the ASCII layout.
    private func baseCharacters(_ press: KeyPress) -> (String, String)? {
        if Self.isPrintableASCII(press.characters) {
            let shifted = Self.isPrintableASCII(press.shiftedCharacters) ? press.shiftedCharacters : press.characters
            return (press.characters, shifted)
        }
        if let ascii = press.asciiCharacters, Self.isPrintableASCII(ascii) {
            let shifted = press.asciiShiftedCharacters.flatMap { Self.isPrintableASCII($0) ? $0 : nil } ?? ascii
            return (ascii, shifted)
        }
        // A non-ASCII letter with no ASCII equivalent can still be sent as itself.
        if press.characters.count == 1, let c = press.characters.unicodeScalars.first, c.value >= 0xA0 {
            return (press.characters, press.shiftedCharacters.count == 1 ? press.shiftedCharacters : press.characters)
        }
        return nil
    }

    private static func isPrintableASCII(_ s: String) -> Bool {
        s.unicodeScalars.count == 1 && (0x20 ... 0x7E).contains(s.unicodeScalars.first!.value)
    }

    /// Keys that have a name in nvim, by `kVK_*` code. Keypad digits and
    /// operators are left out on purpose: they type their character.
    static let specialKeys: [UInt16: String] = [
        0x24: "CR",        // Return
        0x4C: "kEnter",    // keypad Enter
        0x30: "Tab",
        0x33: "BS",        // Delete (backspace)
        0x75: "Del",       // Forward Delete
        0x35: "Esc",
        0x72: "Insert",    // Help, where Insert sits on PC keyboards
        0x73: "Home",
        0x77: "End",
        0x74: "PageUp",
        0x79: "PageDown",
        0x7B: "Left",
        0x7C: "Right",
        0x7D: "Down",
        0x7E: "Up",
        0x7A: "F1", 0x78: "F2", 0x63: "F3", 0x76: "F4", 0x60: "F5",
        0x61: "F6", 0x62: "F7", 0x64: "F8", 0x65: "F9", 0x6D: "F10",
        0x67: "F11", 0x6F: "F12", 0x69: "F13", 0x6B: "F14", 0x71: "F15",
        0x6A: "F16", 0x40: "F17", 0x4F: "F18", 0x50: "F19", 0x5A: "F20",
    ]
}
