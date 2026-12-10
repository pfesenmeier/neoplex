import Testing
@testable import NeoplexCore

/// Key presses as the app describes them, and what nvim should get.
struct KeyTranslatorTests {
    // kVK_* codes used below.
    static let a: UInt16 = 0x00, s: UInt16 = 0x01, j: UInt16 = 0x26, w: UInt16 = 0x0D, q: UInt16 = 0x0C
    static let two: UInt16 = 0x13, comma: UInt16 = 0x2B, backslash: UInt16 = 0x2A, space: UInt16 = 0x31
    static let left: UInt16 = 0x7B, tab: UInt16 = 0x30, ret: UInt16 = 0x24, f5: UInt16 = 0x60, esc: UInt16 = 0x35

    func press(_ code: UInt16, _ mods: KeyPress.Modifiers = [], _ chars: String, _ shifted: String? = nil,
               ascii: String? = nil, asciiShifted: String? = nil) -> KeyPress {
        KeyPress(keyCode: code, modifiers: mods, characters: chars, shiftedCharacters: shifted,
                 asciiCharacters: ascii, asciiShiftedCharacters: asciiShifted)
    }

    @Test func plainTextGoesToTheInputSystem() {
        let t = KeyTranslator()
        #expect(t.translate(press(Self.a, [], "a")) == .text)
        #expect(t.translate(press(Self.a, .shift, "a", "A")) == .text)
        // Option without Meta types special characters and dead keys.
        #expect(t.translate(press(Self.j, .leftOption, "j")) == .text)
    }

    @Test func controlChords() {
        let t = KeyTranslator()
        #expect(t.translate(press(Self.w, .control, "w")) == .input("<C-w>"))
        #expect(t.translate(press(Self.a, [.control, .shift], "a", "A")) == .input("<C-S-a>"))
        // Shift already picked "@", so it isn't sent again.
        #expect(t.translate(press(Self.two, [.control, .shift], "2", "@")) == .input("<C-@>"))
        #expect(t.translate(press(Self.space, .control, " ")) == .input("<C-Space>"))
        #expect(t.translate(press(Self.backslash, .control, "\\")) == .input("<C-Bslash>"))
    }

    @Test func controlUsesTheASCIILayoutOnNonLatinLayouts() {
        let t = KeyTranslator()
        // Russian: the W key types "ц".
        #expect(t.translate(press(Self.w, .control, "ц", "Ц", ascii: "w", asciiShifted: "W")) == .input("<C-w>"))
        // AZERTY types ASCII, so its own letter wins: the key at Q's place is "a".
        #expect(t.translate(press(Self.q, .control, "a")) == .input("<C-a>"))
    }

    @Test func commandChordsGoToNvimExceptTheAppShortcuts() {
        let t = KeyTranslator()
        #expect(t.translate(press(Self.s, .command, "s")) == .input("<D-s>"))
        #expect(t.translate(press(Self.s, [.command, .shift], "s", "S")) == .input("<D-S-s>"))
        #expect(t.translate(press(Self.left, .command, "")) == .input("<D-Left>"))
        for (code, key) in [(Self.q, "q"), (Self.w, "w"), (Self.comma, ","), (0x32 as UInt16, "`"), (0x2D as UInt16, "n"),
                            (0x04 as UInt16, "h"), (0x2E as UInt16, "m")] {
            #expect(t.translate(press(code, .command, key)) == .appShortcut, "⌘\(key)")
        }
        #expect(t.translate(press(0x04, [.command, .option], "h")) == .appShortcut)
        // Text size: ⌘= and ⌘+ (Shift-= on US keyboards), ⌘- and ⌘0.
        #expect(t.translate(press(0x18, .command, "=", "+")) == .appShortcut)
        #expect(t.translate(press(0x18, [.command, .shift], "=", "+")) == .appShortcut)
        #expect(t.translate(press(0x1B, .command, "-", "_")) == .appShortcut)
        #expect(t.translate(press(0x1D, .command, "0", ")")) == .appShortcut)
        // ⇧⌘O opens the server switcher; plain ⌘O is nvim's.
        #expect(t.translate(press(0x1F, [.command, .shift], "o", "O")) == .appShortcut)
        #expect(t.translate(press(0x1F, .command, "o")) == .input("<D-o>"))
        // With Control too, it's nvim's.
        #expect(t.translate(press(Self.w, [.command, .control], "w")) == .input("<C-D-w>"))
        // Option never composes text with Command down.
        #expect(t.translate(press(Self.j, [.command, .rightOption], "j")) == .input("<M-D-j>"))
    }

    @Test func optionAsMetaPerSide() {
        let left = KeyTranslator(optionAsMeta: .left)
        #expect(left.translate(press(Self.j, .leftOption, "j")) == .input("<M-j>"))
        #expect(left.translate(press(Self.j, .rightOption, "j")) == .text)
        #expect(left.translate(press(Self.j, [.leftOption, .shift], "j", "J")) == .input("<M-S-j>"))
        #expect(left.translate(press(Self.comma, [.leftOption, .shift], ",", "<")) == .input("<M-lt>"))

        let right = KeyTranslator(optionAsMeta: .right)
        #expect(right.translate(press(Self.j, .leftOption, "j")) == .text)
        #expect(right.translate(press(Self.j, .rightOption, "j")) == .input("<M-j>"))

        let both = KeyTranslator(optionAsMeta: .both)
        #expect(both.translate(press(Self.backslash, [.rightOption, .shift], "\\", "|")) == .input("<M-Bar>"))
    }

    @Test func namedKeys() {
        let t = KeyTranslator()
        #expect(t.translate(press(Self.esc, [], "\u{1B}")) == .input("<Esc>"))
        #expect(t.translate(press(Self.ret, [], "\r")) == .input("<CR>"))
        #expect(t.translate(press(Self.tab, .shift, "\t")) == .input("<S-Tab>"))
        #expect(t.translate(press(Self.left, [.control, .shift], "")) == .input("<C-S-Left>"))
        // Option on a named key is always Meta; it types nothing anyway.
        #expect(t.translate(press(Self.left, .leftOption, "")) == .input("<M-Left>"))
        #expect(t.translate(press(Self.f5, [], "")) == .input("<F5>"))
    }

    @Test func textEscaping() {
        #expect(KeyTranslator.escape("a<b>\\|c") == "a<lt>b>\\|c")
        #expect(KeyTranslator.escape("é") == "é")
    }

    @Test func clipboardText() {
        #expect(ClipboardProvider.text(lines: ["a", "b", ""]) == "a\nb\n")
        #expect(ClipboardProvider.lines(text: "a\nb\n") == ["a", "b", ""])
    }
}
