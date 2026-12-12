import Foundation
import Testing
@testable import NeoplexCore

/// Recordings in fixtures/replay, replayed into the model and compared with
/// the text snapshot committed next to each one, and with the screen text
/// nvim itself reported (`screenstring()`) when the recording was made.
///
/// - `NEOPLEX_UPDATE_SNAPSHOTS=1 scripts/test.sh --filter ReplayFixtureTests`
///   rewrites the `.snapshot` files from the recordings.
/// - `NEOPLEX_RECORD_FIXTURES=1 scripts/test.sh --filter ReplayFixtureTests`
///   records the `.nvrec`, `.screen` and `.snapshot` files again with the
///   nvim on PATH, in one run. Check the new snapshots by eye before
///   committing them.
@Suite(.serialized)
struct ReplayFixtureTests {
    static let fixtures = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
        .appendingPathComponent("fixtures/replay")
    static let env = ProcessInfo.processInfo.environment

    static var recordings: [URL] {
        let names = (try? FileManager.default.contentsOfDirectory(atPath: fixtures.path)) ?? []
        return names.filter { $0.hasSuffix(".nvrec") }.sorted().map { fixtures.appendingPathComponent($0) }
    }

    /// The model after every flush in a recording.
    static func replay(_ url: URL) throws -> Model {
        var model = Model()
        var connection = 0
        for batch in try Replayer.redrawBatches(from: Recording.read(contentsOf: url)) {
            // A reattach starts from an empty model, as the app does.
            if batch.connection != connection {
                connection = batch.connection
                model = Model()
            }
            model.apply(batch.events)
        }
        return model
    }

    @Test func recordingsReplayToTheirSnapshots() throws {
        let recordings = Self.recordings
        #expect(!recordings.isEmpty, "no recordings in \(Self.fixtures.path)")
        for url in recordings {
            let model = try Self.replay(url)
            // What nvim said was on screen, one line per row.
            let screenURL = url.deletingPathExtension().appendingPathExtension("screen")
            let screen = try String(contentsOf: screenURL, encoding: .utf8)
            let rows = try #require(model.grids[1]).rows.map { $0.map(\.text).joined() }
            #expect(rows.joined(separator: "\n") + "\n" == screen, "\(url.lastPathComponent) differs from nvim's screen")

            let actual = model.textSnapshot()
            let snapshotURL = url.deletingPathExtension().appendingPathExtension("snapshot")
            if Self.env["NEOPLEX_UPDATE_SNAPSHOTS"] != nil {
                try actual.write(to: snapshotURL, atomically: true, encoding: .utf8)
                continue
            }
            let expected = try String(contentsOf: snapshotURL, encoding: .utf8)
            #expect(actual == expected, "\(url.lastPathComponent) no longer replays to its snapshot")
        }
    }

    // MARK: - Recording

    /// Ex commands and keys, run one at a time in a real nvim.
    enum Step {
        case ex(String)
        case keys(String)
    }

    static let sample: String = {
        var lines: [String] = []
        for i in 1 ... 120 {
            var line = String(format: "line %03d", i)
            switch i % 5 {
            case 0: line += "\twide 漢字かな and more"
            case 1: line += " combining e\u{301} and tab\tend"
            case 2: line += " " + String(repeating: "long text ", count: 12)
            case 3: line += " emoji 🙂 x"
            default: line += " plain"
            }
            lines.append(line)
        }
        return lines.joined(separator: "\n") + "\n"
    }()

    static let scenarios: [(name: String, steps: [Step])] = [
        // Full-width and partial-width grid_scroll, a vertical split and wide characters.
        ("scroll-split", [
            .ex("set number"),
            .keys("<C-d>"),
            .keys("3<C-e>"),
            .keys("<C-y>"),
            .ex("vsplit"),
            .keys("20<C-e>"),
            .keys("<C-w>lG"),
            .keys("5<C-y>"),
        ]),
        // Every attribute and underline style, plus a built-in colorscheme.
        ("highlights", [
            .ex("colorscheme retrobox"),
            .ex("set cursorline"),
            .ex("hi NpBold gui=bold guifg=#ff8800"),
            .ex("hi NpItalic gui=italic"),
            .ex("hi NpReverse gui=reverse"),
            .ex("hi NpStrike gui=strikethrough"),
            .ex("hi NpUnder gui=underline"),
            .ex("hi NpCurl gui=undercurl guisp=#ff0000"),
            .ex("hi NpDouble gui=underdouble guisp=#00ff00"),
            .ex("hi NpDotted gui=underdotted"),
            .ex("hi NpDashed gui=underdashed guisp=#0088ff"),
            .ex("call matchaddpos('NpBold', [1])"),
            .ex("call matchaddpos('NpItalic', [2])"),
            .ex("call matchaddpos('NpReverse', [3])"),
            .ex("call matchaddpos('NpStrike', [4])"),
            .ex("call matchaddpos('NpUnder', [5])"),
            .ex("call matchaddpos('NpCurl', [6])"),
            .ex("call matchaddpos('NpDouble', [7])"),
            .ex("call matchaddpos('NpDotted', [8])"),
            .ex("call matchaddpos('NpDashed', [9])"),
            .keys("4j"),
        ]),
    ]

    @Test(.enabled(if: env["NEOPLEX_RECORD_FIXTURES"] != nil, "set NEOPLEX_RECORD_FIXTURES=1 to record"),
          .timeLimit(.minutes(1)))
    func recordFixtures() async throws {
        let environment = NvimIntegrationTests.environment
        let nvim = try #require(NvimIntegrationTests.nvim, "nvim not found")
        let workDir = FileManager.default.temporaryDirectory.appendingPathComponent("neoplex-fixtures-\(UUID())")
        try FileManager.default.createDirectory(at: workDir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: workDir) }
        try Self.sample.write(to: workDir.appendingPathComponent("sample.txt"), atomically: true, encoding: .utf8)

        for scenario in Self.scenarios {
            let url = Self.fixtures.appendingPathComponent("\(scenario.name).nvrec")
            var options = NvimClient.Options(executable: nvim, environment: environment)
            options.extraArguments = ["--clean", "-n"]
            options.allowOlderNvim = true
            options.recordURL = url
            options.workingDirectory = workDir
            options.files = ["sample.txt"]
            let (stream, continuation) = AsyncStream<NvimClient.Event>.makeStream()
            let client = try NvimClient(options: options) { event in
                continuation.yield(event)
                if case .closed = event { continuation.finish() }
            }
            try await client.start()
            for step in scenario.steps {
                switch step {
                case let .ex(command):
                    _ = try await client.rpc.request("nvim_command", [.string(command)])
                case let .keys(keys):
                    // Typed and run before the request returns ("x"), unlike nvim_input.
                    _ = try await client.rpc.request("nvim_exec_lua", [
                        "vim.api.nvim_feedkeys(vim.api.nvim_replace_termcodes(..., true, false, true), 'tx', false)",
                        [.string(keys)],
                    ])
                }
            }
            _ = try await client.rpc.request("nvim_command", ["redraw"])
            // screenstring() gives "" for the right half of a wide character, like grid_line.
            let screen = try await client.rpc.request("nvim_exec_lua", [
                """
                local rows = {}
                for r = 1, vim.o.lines do
                  local cells = {}
                  for c = 1, vim.o.columns do cells[c] = vim.fn.screenstring(r, c) end
                  rows[r] = table.concat(cells)
                end
                return table.concat(rows, "\\n") .. "\\n"
                """,
                [],
            ])
            try #require(screen.stringValue).write(
                to: url.deletingPathExtension().appendingPathExtension("screen"), atomically: true, encoding: .utf8)
            try await Task.sleep(for: .milliseconds(300))
            client.terminate()
            for await _ in stream {}

            // Write the snapshot too, so one run leaves all three files in step.
            try Self.replay(url).textSnapshot().write(
                to: url.deletingPathExtension().appendingPathExtension("snapshot"), atomically: true, encoding: .utf8)
        }
    }
}
