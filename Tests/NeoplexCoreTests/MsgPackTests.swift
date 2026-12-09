import Testing
@testable import NeoplexCore

struct MsgPackTests {
    static let samples: [MsgPackValue] = [
        nil, true, false,
        0, 1, 127, 128, 255, 256, 65535, 65536, .uint(UInt64(UInt32.max)), .uint(UInt64(UInt32.max) + 1), .uint(.max),
        -1, -32, -33, -128, -129, -32768, -32769, .int(Int64(Int32.min)), .int(Int64(Int32.min) - 1), .int(.min),
        1.5, -0.0, .float(.infinity),
        "", "a", .string(String(repeating: "x", count: 31)), .string(String(repeating: "x", count: 32)),
        .string(String(repeating: "y", count: 300)), .string(String(repeating: "z", count: 70000)), "héllo ✓ 漢字 🎉",
        .binary([]), .binary([1, 2, 3]), .binary(Array(repeating: 7, count: 300)),
        [], [1, "two", [3]], .array(Array(repeating: 1, count: 16)), .array(Array(repeating: nil, count: 70000)),
        [:], ["a": 1, 2: "b"], .map((0 ..< 20).map { (.int(Int64($0)), .bool($0 % 2 == 0)) }),
        .ext(type: 0, data: [1]), .ext(type: 1, data: [1, 2]), .ext(type: 2, data: [1, 2, 3, 4]),
        .ext(type: -5, data: Array(repeating: 9, count: 8)), .ext(type: 3, data: Array(repeating: 9, count: 16)),
        .ext(type: 4, data: [1, 2, 3]), .ext(type: 5, data: Array(repeating: 1, count: 300)),
    ]

    // A loop rather than test arguments: some samples are 70k elements long,
    // and swift-testing prints every argument in full.
    @Test func everyValueSurvivesEncodeThenDecode() throws {
        for (index, value) in Self.samples.enumerated() {
            let bytes = MsgPackEncoder.encode(value)
            var decoder = MsgPackDecoder(bytes: bytes)
            #expect(try decoder.next() == value, "sample \(index)")
            #expect(decoder.isAtEnd, "sample \(index)")
        }
    }

    @Test func knownEncodings() {
        #expect(MsgPackEncoder.encode(0) == [0x00])
        #expect(MsgPackEncoder.encode(-1) == [0xFF])
        #expect(MsgPackEncoder.encode(200) == [0xCC, 200])
        #expect(MsgPackEncoder.encode(-100) == [0xD0, 0x9C])
        #expect(MsgPackEncoder.encode("ab") == [0xA2, 0x61, 0x62])
        #expect(MsgPackEncoder.encode([1, 2]) == [0x92, 0x01, 0x02])
        #expect(MsgPackEncoder.encode(["a": nil]) == [0x81, 0xA1, 0x61, 0xC0])
        #expect(MsgPackEncoder.encode(1.0) == [0xCB, 0x3F, 0xF0, 0, 0, 0, 0, 0, 0])
    }

    @Test func decodesFloat32() throws {
        #expect(try MsgPackDecoder.decode([0xCA, 0x3F, 0xC0, 0x00, 0x00]) == .float(1.5))
    }

    @Test func everyProperPrefixIsTruncated() {
        for (index, value) in Self.samples.enumerated() {
            let bytes = MsgPackEncoder.encode(value)
            guard bytes.count < 2000 else { continue }
            for length in 0 ..< bytes.count {
                #expect(throws: MsgPackDecodeError.truncated, "sample \(index) cut at \(length)") {
                    try MsgPackDecoder.decode(Array(bytes[0 ..< length]))
                }
            }
        }
    }

    @Test func hugeClaimedLengthsDoNotAllocate() {
        for marker: UInt8 in [0xC6, 0xDB, 0xDD, 0xDF, 0xC9] {
            #expect(throws: MsgPackDecodeError.truncated) { try MsgPackDecoder.decode([marker, 0xFF, 0xFF, 0xFF, 0xFF, 0x00]) }
        }
    }

    @Test func invalidMarker() {
        #expect(throws: MsgPackDecodeError.invalidMarker(0xC1)) { try MsgPackDecoder.decode([0xC1]) }
    }

    @Test func deepNestingIsRejected() {
        let bytes = [UInt8](repeating: 0x91, count: 10_000) + [0x00]
        #expect(throws: MsgPackDecodeError.tooDeep) { try MsgPackDecoder.decode(bytes) }
    }

    @Test func streamDecoderHandlesEverySplitPoint() throws {
        let values: [MsgPackValue] = [[2, "redraw", [["flush"]]], "x", .array(Array(repeating: 1, count: 20)), nil]
        let bytes = values.flatMap(MsgPackEncoder.encode)
        for split in 0 ... bytes.count {
            var stream = MsgPackStreamDecoder()
            var out: [MsgPackValue] = []
            for chunk in [bytes[0 ..< split], bytes[split...]] {
                stream.append(chunk)
                while let v = try stream.next() { out.append(v) }
            }
            #expect(out == values)
            #expect(stream.pendingByteCount == 0)
        }
    }

    @Test func randomBytesNeverCrash() {
        var rng = SplitMix64(seed: 42)
        for _ in 0 ..< 20_000 {
            let bytes = (0 ..< Int(rng.next() % 64)).map { _ in UInt8(truncatingIfNeeded: rng.next()) }
            var decoder = MsgPackDecoder(bytes: bytes)
            while (try? decoder.next()) != nil, !decoder.isAtEnd {}
        }
    }

    @Test func mutatedValidMessagesNeverCrash() {
        var rng = SplitMix64(seed: 7)
        let base = MsgPackEncoder.encode([2, "redraw", [["grid_line", [1, 0, 0, [["a", 1, 3], ["b"]], false]]]])
        for _ in 0 ..< 20_000 {
            var bytes = base
            for _ in 0 ... rng.next() % 4 {
                bytes[Int(rng.next() % UInt64(bytes.count))] = UInt8(truncatingIfNeeded: rng.next())
            }
            if let value = try? MsgPackDecoder.decode(bytes), let message = try? RPCMessage(value),
               case let .notification(_, params) = message
            {
                _ = RedrawEvent.decode(redrawParams: params)
            }
        }
    }

    @Test func nvimHandles() {
        let window = NvimHandle.window(1000)
        #expect(NvimHandle(window.msgPackValue) == window)
        #expect(NvimHandle(.ext(type: 0, data: [0x05])) == .buffer(5))
        #expect(NvimHandle(.ext(type: 9, data: [0x05])) == nil)
        #expect(NvimHandle(.ext(type: 0, data: [0xC1])) == nil)
    }
}

/// A small deterministic random generator, so fuzz failures reproduce.
struct SplitMix64: RandomNumberGenerator {
    var state: UInt64
    init(seed: UInt64) { state = seed }
    mutating func next() -> UInt64 {
        state &+= 0x9E37_79B9_7F4A_7C15
        var z = state
        z = (z ^ (z >> 30)) &* 0xBF58_476D_1CE4_E5B9
        z = (z ^ (z >> 27)) &* 0x94D0_49BB_1331_11EB
        return z ^ (z >> 31)
    }
}
