/// The `guifont` option, parsed.
///
/// The format is a comma-separated list of fonts, the first preferred and
/// the rest used for characters it lacks. Each entry is a name followed by
/// `:`-separated options: `hN` is the size in points (decimals allowed),
/// `b` and `i` ask for bold and italic. In a name `_` stands for a space,
/// and `\,` or `\:` for a literal comma or colon. Other options (`w`, `c`,
/// `q`, …) are kept so they survive a size change, but have no effect.
public struct GuiFont: Sendable, Equatable {
    public struct Entry: Sendable, Equatable {
        public var name: String
        public var size: Double?
        public var bold = false
        public var italic = false
        /// Options this GUI doesn't use, without their leading `:`.
        public var otherOptions: [String] = []

        public init(name: String, size: Double? = nil, bold: Bool = false, italic: Bool = false, otherOptions: [String] = []) {
            self.name = name
            self.size = size
            self.bold = bold
            self.italic = italic
            self.otherOptions = otherOptions
        }
    }

    public var entries: [Entry]

    public init(entries: [Entry]) {
        self.entries = entries
    }

    /// The size of the first font that names one.
    public var size: Double? { entries.lazy.compactMap(\.size).first }

    /// Parses an option value. An empty value, or `*` (which asks other GUIs
    /// for a font picker), means the default font and gives no entries.
    public init(parsing value: String) {
        var entries: [Entry] = []
        for part in Self.split(value, on: ",") {
            let fields = Self.split(part, on: ":")
            let name = Self.unescape(fields[0]).replacingOccurrences(of: "_", with: " ").trimmed
            guard !name.isEmpty, name != "*" else { continue }
            var entry = Entry(name: name)
            for raw in fields.dropFirst() {
                let option = raw.trimmed
                if option == "b" {
                    entry.bold = true
                } else if option == "i" {
                    entry.italic = true
                } else if option.hasPrefix("h"), let size = Double(option.dropFirst()), size > 0 {
                    entry.size = size
                } else if !option.isEmpty {
                    entry.otherOptions.append(option)
                }
            }
            entries.append(entry)
        }
        self.entries = entries
    }

    /// Back to option syntax. Spaces in names are written as `_`, which is
    /// how they have to be typed after `:set guifont=`.
    public var optionValue: String {
        entries.map { entry in
            var parts = [entry.name.replacingOccurrences(of: ",", with: "\\,")
                .replacingOccurrences(of: ":", with: "\\:")
                .replacingOccurrences(of: " ", with: "_")]
            if let size = entry.size { parts.append("h" + Self.format(size)) }
            if entry.bold { parts.append("b") }
            if entry.italic { parts.append("i") }
            parts += entry.otherOptions
            return parts.joined(separator: ":")
        }.joined(separator: ",")
    }

    /// The same fonts at another size. Every entry gets the size, so
    /// fallbacks stay in step with the main font.
    public func withSize(_ size: Double) -> GuiFont {
        GuiFont(entries: entries.map { var e = $0; e.size = size; return e })
    }

    /// Whole sizes without a decimal point, others with at most two places.
    static func format(_ size: Double) -> String {
        let rounded = (size * 100).rounded() / 100
        if rounded == rounded.rounded() { return String(Int(rounded)) }
        var s = String(rounded)
        while s.hasSuffix("0") { s.removeLast() }
        return s
    }

    /// Splits on `separator`, except where a backslash escapes it. The
    /// backslash stays in place, for `unescape` to remove later.
    private static func split(_ s: String, on separator: Character) -> [String] {
        var parts: [String] = []
        var current = ""
        var escaped = false
        for c in s {
            if escaped {
                current.append(c)
                escaped = false
            } else if c == "\\" {
                current.append(c)
                escaped = true
            } else if c == separator {
                parts.append(current)
                current = ""
            } else {
                current.append(c)
            }
        }
        parts.append(current)
        return parts
    }

    private static func unescape(_ s: String) -> String {
        var out = ""
        var escaped = false
        for c in s {
            if !escaped, c == "\\" {
                escaped = true
                continue
            }
            out.append(c)
            escaped = false
        }
        return out
    }
}

private extension String {
    var trimmed: String {
        var s = Substring(self)
        while s.first?.isWhitespace == true { s.removeFirst() }
        while s.last?.isWhitespace == true { s.removeLast() }
        return String(s)
    }
}

extension Model {
    /// `guifont` as nvim last set it. Empty until nvim sends it.
    public var guifont: GuiFont { GuiFont(parsing: options["guifont"]?.stringValue ?? "") }

    /// `linespace`: extra points between rows. 0 until nvim sends it.
    public var linespace: Int { options["linespace"]?.intValue ?? 0 }
}
