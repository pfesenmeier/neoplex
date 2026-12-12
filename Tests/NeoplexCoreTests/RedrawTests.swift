import Foundation
import Testing
@testable import NeoplexCore

struct RedrawTests {
    @Test func gridLineWithRepeatsAndOmittedHighlights() {
        let params: [MsgPackValue] = [
            ["grid_line", [1, 2, 3, [["a", 5], ["b"], [" ", 0, 4], ["漢", 6], [""]], true]],
        ]
        #expect(RedrawEvent.decode(redrawParams: params) == [
            .gridLine(grid: 1, row: 2, colStart: 3, cells: [
                GridLineCell(text: "a", hlID: 5),
                GridLineCell(text: "b"),
                GridLineCell(text: " ", hlID: 0, repeatCount: 4),
                GridLineCell(text: "漢", hlID: 6),
                GridLineCell(text: ""),
            ], wrap: true),
        ])
    }

    @Test func oneBatchHoldsSeveralCalls() {
        let params: [MsgPackValue] = [
            ["grid_resize", [1, 80, 24]],
            ["grid_cursor_goto", [1, 0, 0], [1, 5, 7]],
            ["flush", []],
        ]
        #expect(RedrawEvent.decode(redrawParams: params) == [
            .gridResize(grid: 1, width: 80, height: 24),
            .gridCursorGoto(grid: 1, row: 0, col: 0),
            .gridCursorGoto(grid: 1, row: 5, col: 7),
            .flush,
        ])
    }

    @Test func highlightsAndColors() {
        let params: [MsgPackValue] = [
            ["default_colors_set", [0xFFFFFF, 0x000000, 0xFF0000, 15, 0]],
            ["hl_attr_define", [3, ["foreground": 0x112233, "bold": true, "undercurl": true, "special": 0xFF0000], [:], []]],
        ]
        var attrs = HighlightAttributes()
        attrs.foreground = 0x112233
        attrs.special = 0xFF0000
        attrs.bold = true
        attrs.underline = .undercurl
        #expect(RedrawEvent.decode(redrawParams: params) == [
            .defaultColorsSet(foreground: 0xFFFFFF, background: 0, special: 0xFF0000),
            .hlAttrDefine(id: 3, attributes: attrs),
        ])
    }

    @Test func unsetDefaultColorsDecodeAsNil() {
        let events = RedrawEvent.decode(redrawParams: [
            ["default_colors_set", [-1, 0x1C1C1C, -1, -1, -1]],
        ])
        #expect(events == [.defaultColorsSet(foreground: nil, background: 0x1C1C1C, special: nil)])
        #expect(events[0].summary == "default_colors_set fg=unset bg=#1c1c1c sp=unset")
    }

    @Test func modesAndOptions() {
        let events = RedrawEvent.decode(redrawParams: [
            ["mode_info_set", [true, [["name": "normal", "short_name": "n", "cursor_shape": "block", "cell_percentage": 0]]]],
            ["mode_change", ["insert", 1]],
            ["option_set", ["guifont", "Menlo:h14"], ["linespace", 0]],
        ])
        guard case let .modeInfoSet(true, modes) = events.first else {
            Issue.record("expected mode_info_set")
            return
        }
        #expect(modes.first?.cursorShape == .block)
        #expect(modes.first?.shortName == "n")
        #expect(events.dropFirst().elementsEqual([
            .modeChange(mode: "insert", index: 1),
            .optionSet(name: "guifont", value: "Menlo:h14"),
            .optionSet(name: "linespace", value: 0),
        ]))
    }

    @Test func unknownAndMalformedEventsDoNotThrow() {
        let events = RedrawEvent.decode(redrawParams: [
            ["win_viewport", [2, "w", 0, 10, 0, 0, 100, 0]],
            ["grid_resize", ["one", 80]],
            "not-a-batch",
            [],
        ])
        #expect(events.map(\.name) == ["win_viewport", "grid_resize"])
        guard case .unknown = events[0], case .malformed = events[1] else {
            Issue.record("expected unknown then malformed")
            return
        }
    }

    @Test func batcherSplitsOnFlushAcrossNotifications() {
        var batcher = RedrawBatcher()
        #expect(batcher.add([.gridClear(grid: 1)]).isEmpty)
        #expect(batcher.pendingCount == 1)
        let batches = batcher.add([.bell, .flush, .gridClear(grid: 1), .flush, .busyStart])
        #expect(batches == [[.gridClear(grid: 1), .bell, .flush], [.gridClear(grid: 1), .flush]])
        #expect(batcher.pendingCount == 1)
    }
}

struct RecordingTests {
    @Test func roundTripAndTruncatedTail() throws {
        let entries = [
            Recording.Entry(direction: .toNvim, timestamp: 0, bytes: [1, 2, 3]),
            Recording.Entry(direction: .fromNvim, timestamp: 1_500_000, bytes: []),
            Recording.Entry(direction: .fromNvim, timestamp: .max, bytes: Array(repeating: 9, count: 1000)),
        ]
        let data = Recording.magic + entries.flatMap(Recording.encode)
        #expect(try Recording.decode(data) == entries)
        #expect(try Recording.decode(Array(data.dropLast(10))) == Array(entries.prefix(2)))
        #expect(throws: Recording.ReadError.self) { try Recording.decode(Array(data.dropLast(10)), allowTruncatedTail: false) }
        #expect(throws: Recording.ReadError.self) { try Recording.decode([1, 2, 3]) }
    }

    @Test func unknownDirectionIsCorruptionNotTruncation() {
        var data = Recording.magic + Recording.encode(Recording.Entry(direction: .toNvim, timestamp: 0, bytes: [1]))
        data += Recording.encode(Recording.Entry(direction: .fromNvim, timestamp: 1, bytes: [2]))
        data[Recording.magic.count + 14] = 7  // the second entry's direction byte
        #expect(throws: Recording.ReadError.self) { try Recording.decode(data) }
    }

    @Test func writerAndReplayer() throws {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent("neoplex-test-\(UUID()).nvrec")
        defer { try? FileManager.default.removeItem(at: url) }
        let writer = try RecordingWriter(url: url)
        let redraw = RPCMessage.notification(method: "redraw", params: [["grid_clear", [1]], ["flush", []]]).encoded
        writer.record(.toNvim, RPCMessage.request(id: 1, method: "nvim_ui_attach", params: [80, 24, [:]]).encoded)
        // Split one message across two chunks, as a pipe read might.
        writer.record(.fromNvim, Array(redraw.prefix(5)))
        writer.record(.fromNvim, Array(redraw.dropFirst(5)))
        writer.close()

        let entries = try Recording.read(contentsOf: url)
        #expect(entries.count == 3)
        let messages = try Replayer.messages(from: entries)
        #expect(messages.map(\.direction) == [.toNvim, .fromNvim])
        let batches = try Replayer.redrawBatches(from: entries)
        #expect(batches.map(\.events) == [[.gridClear(grid: 1), .flush]])
    }
}

struct LoginEnvironmentTests {
    @Test func parseSkipsProfileOutput() {
        let bytes = Array("Welcome!\n__NEOPLEX_ENV_START__\0PATH=/a:/b\0EQ=x=y\0MULTI=line1\nline2\0".utf8)
        #expect(LoginEnvironment.parse(bytes) == ["PATH": "/a:/b", "EQ": "x=y", "MULTI": "line1\nline2"])
        #expect(LoginEnvironment.parse(Array("PATH=/a\0".utf8)) == nil)
    }

    // Only the Mac app reads the login shell; WSL and CI shells may not export HOME this way.
    @Test(.enabled(if: isMac)) func readsTheRealLoginShell() {
        let env = LoginEnvironment.read(fallback: ["SHELL": ProcessInfo.processInfo.environment["SHELL"] ?? "/bin/zsh"])
        #expect(env["PATH"] != nil)
        #expect(env["HOME"] != nil)
    }

    /// An interactive shell ignores SIGTERM; a shell that hangs must still be gone after the timeout.
    @Test func hungShellIsKilledOnTimeout() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("neoplex-shell-\(UUID())")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        let pidFile = dir.appendingPathComponent("pid")
        let shell = dir.appendingPathComponent("hang.sh")
        try "#!/bin/sh\ntrap '' TERM\necho $$ > '\(pidFile.path)'\nwhile :; do sleep 0.1; done\n"
            .write(to: shell, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: shell.path)

        let env = LoginEnvironment.read(shell: shell.path, timeout: 0.5, fallback: ["PATH": "fallback"])
        #expect(env == ["PATH": "fallback"])

        let pid = try #require(Int32(try String(contentsOf: pidFile, encoding: .utf8)
            .trimmingCharacters(in: .whitespacesAndNewlines)))
        // SIGKILL lands at once, but the process lingers until it is reaped.
        var alive = true
        for _ in 0 ..< 50 where alive {
            alive = kill(pid, 0) == 0
            if alive { usleep(20_000) }
        }
        #expect(!alive)
    }

    /// Launched from a terminal, an interactive shell sharing that terminal gets
    /// stopped by job control and only ends at the timeout. The shell must run
    /// in its own session, with no controlling terminal.
    // BSD ps prints "??" for no terminal; procps prints "?".
    @Test(.enabled(if: isMac)) func shellRunsInItsOwnSessionWithoutATerminal() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("neoplex-shell-\(UUID())")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        let shell = dir.appendingPathComponent("report.sh")
        try """
            #!/bin/sh
            printf '%s\\0' __NEOPLEX_ENV_START__
            printf 'PATH=/report\\0STAT=%s\\0TTY=%s\\0' "$(/bin/ps -o stat= -p $$)" "$(/bin/ps -o tty= -p $$)"
            """
            .write(to: shell, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: shell.path)

        let env = LoginEnvironment.read(shell: shell.path, timeout: 5, fallback: ["PATH": "fallback"])
        #expect(env["PATH"] == "/report")
        // `s` in the state column marks a session leader; `??` means no controlling terminal.
        #expect(env["STAT"]?.contains("s") == true)
        #expect(env["TTY"]?.trimmingCharacters(in: .whitespaces) == "??")
    }

    @Test func versionOrdering() {
        let v = NvimVersion(apiInfo: [1, ["version": ["major": 0, "minor": 13, "patch": 0, "prerelease": true]]])
        #expect(v == NvimVersion(major: 0, minor: 13, patch: 0, prerelease: true))
        #expect(v! >= NvimVersion.minimum)
        #expect(NvimVersion(major: 0, minor: 12, patch: 7) < NvimVersion.minimum)
        #expect(NvimVersion(apiInfo: [1, [:]]) == nil)
    }
}
