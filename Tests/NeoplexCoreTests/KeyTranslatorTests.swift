import Foundation
import Testing
@testable import NeoplexCore

/// The Mac cases in fixtures/keys.json, shared with the Windows tests.
struct KeyTranslatorTests {
    struct Table: Decodable {
        var escape: [EscapeCase]
        var mac: [KeyCase]
    }

    struct EscapeCase: Decodable, Sendable, CustomTestStringConvertible {
        var text: String
        var expect: String
        var testDescription: String { text }
    }

    struct KeyCase: Decodable, Sendable, CustomTestStringConvertible {
        var name: String
        var code: UInt16
        var mods: [String]?
        var chars: String
        var shifted: String?
        var ascii: String?
        var asciiShifted: String?
        var optionAsMeta: String?
        var expect: String

        var testDescription: String {
            ((mods ?? []).map { $0 + "+" }.joined()) + name + (optionAsMeta.map { " (Meta: \($0))" } ?? "")
        }
    }

    static let table: Table = {
        let url = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("fixtures/keys.json")
        do {
            return try JSONDecoder().decode(Table.self, from: Data(contentsOf: url))
        } catch {
            fatalError("can't read \(url.path): \(error)")
        }
    }()

    @Test(arguments: table.mac)
    func translates(_ c: KeyCase) throws {
        var modifiers: KeyPress.Modifiers = []
        for m in c.mods ?? [] {
            switch m {
            case "shift": modifiers.insert(.shift)
            case "control": modifiers.insert(.control)
            case "leftOption": modifiers.insert(.leftOption)
            case "rightOption": modifiers.insert(.rightOption)
            case "command": modifiers.insert(.command)
            default: Issue.record("unknown modifier \(m)")
            }
        }
        let meta = try #require(OptionAsMeta(rawValue: c.optionAsMeta ?? "none"))
        let press = KeyPress(keyCode: c.code, modifiers: modifiers, characters: c.chars, shiftedCharacters: c.shifted,
                             asciiCharacters: c.ascii, asciiShiftedCharacters: c.asciiShifted)
        let actual: String = switch KeyTranslator(optionAsMeta: meta).translate(press) {
        case let .input(keys): keys
        case .text: "text"
        case .appShortcut: "app"
        }
        #expect(actual == c.expect)
    }

    @Test(arguments: table.escape)
    func escapes(_ c: EscapeCase) {
        #expect(KeyTranslator.escape(c.text) == c.expect)
    }

    @Test func clipboardText() {
        #expect(ClipboardProvider.text(lines: ["a", "b", ""]) == "a\nb\n")
        #expect(ClipboardProvider.lines(text: "a\nb\n") == ["a", "b", ""])
    }
}
