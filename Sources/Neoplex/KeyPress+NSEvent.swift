import AppKit
import Carbon.HIToolbox
import NeoplexCore

extension KeyPress.Modifiers {
    /// The modifier keys held during an event.
    init(_ flags: NSEvent.ModifierFlags) {
        self = []
        if flags.contains(.shift) { insert(.shift) }
        if flags.contains(.control) { insert(.control) }
        if flags.contains(.command) { insert(.command) }
        if flags.contains(.option) {
            // The device-dependent bits tell left and right Option apart.
            let raw = flags.rawValue
            if raw & UInt(NX_DEVICELALTKEYMASK) != 0 { insert(.leftOption) }
            if raw & UInt(NX_DEVICERALTKEYMASK) != 0 { insert(.rightOption) }
            // Synthetic events may carry neither bit; count them as left.
            if isDisjoint(with: .option) { insert(.leftOption) }
        }
    }
}

extension KeyPress {
    /// Describes a key-down event for `KeyTranslator`.
    init(_ event: NSEvent) {
        let mods = Modifiers(event.modifierFlags)

        let plain = event.characters(byApplyingModifiers: []) ?? ""
        let shifted = event.characters(byApplyingModifiers: .shift) ?? plain
        var ascii: String?
        var asciiShifted: String?
        if !plain.unicodeScalars.allSatisfy({ $0.isASCII }) || plain.isEmpty {
            ascii = ASCIILayout.characters(keyCode: event.keyCode, shift: false)
            asciiShifted = ASCIILayout.characters(keyCode: event.keyCode, shift: true)
        }
        self.init(keyCode: event.keyCode, modifiers: mods, characters: plain, shiftedCharacters: shifted,
                  asciiCharacters: ascii, asciiShiftedCharacters: asciiShifted)
    }
}

/// What a key types on the user's ASCII-capable layout. On a Russian or
/// Greek layout this is the Latin layout they switch to, so `<C-w>` is the
/// key with W on it there.
enum ASCIILayout {
    static func characters(keyCode: UInt16, shift: Bool) -> String? {
        guard let source = TISCopyCurrentASCIICapableKeyboardLayoutInputSource()?.takeRetainedValue(),
              let property = TISGetInputSourceProperty(source, kTISPropertyUnicodeKeyLayoutData)
        else { return nil }
        let data = Unmanaged<CFData>.fromOpaque(property).takeUnretainedValue()
        guard let bytes = CFDataGetBytePtr(data) else { return nil }

        var deadKeyState: UInt32 = 0
        var chars = [UniChar](repeating: 0, count: 4)
        var length = 0
        let modifierState = shift ? UInt32(shiftKey >> 8) & 0xFF : 0
        let status = bytes.withMemoryRebound(to: UCKeyboardLayout.self, capacity: 1) { layout in
            UCKeyTranslate(layout, keyCode, UInt16(kUCKeyActionDown), modifierState, UInt32(LMGetKbdType()),
                           OptionBits(kUCKeyTranslateNoDeadKeysBit), &deadKeyState, chars.count, &length, &chars)
        }
        guard status == noErr, length > 0 else { return nil }
        return String(utf16CodeUnits: chars, count: length)
    }
}
