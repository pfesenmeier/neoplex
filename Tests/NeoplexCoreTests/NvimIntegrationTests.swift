import Foundation
import Testing
@testable import NeoplexCore

private let testEnvironment: [String: String] = {
    var env = ProcessInfo.processInfo.environment
    // Don't let the child think it runs inside the editor that launched the tests.
    env["NVIM"] = nil
    return env
}()

private let testNvim = NvimLocator.find(environment: testEnvironment)

/// Runs a real `nvim --embed`. Skipped when nvim isn't installed.
///
/// These attach with `allowOlderNvim` so they also run against a local nvim
/// older than the supported minimum. `tooOldIsRefused` covers the check itself.
@Suite(.enabled(if: testNvim != nil, "nvim not found"), .serialized, .timeLimit(.minutes(1)))
struct NvimIntegrationTests {
    static var environment: [String: String] { testEnvironment }
    static var nvim: URL? { testNvim }

    /// Starts a client whose events go into an async stream.
    func makeClient(allowOld: Bool = true) throws -> (NvimClient, AsyncStream<NvimClient.Event>) {
        var options = NvimClient.Options(executable: Self.nvim!, environment: Self.environment)
        options.extraArguments = ["--clean", "-n"]
        options.allowOlderNvim = allowOld
        let (stream, continuation) = AsyncStream<NvimClient.Event>.makeStream()
        let client = try NvimClient(options: options) { event in
            continuation.yield(event)
            if case .closed = event { continuation.finish() }
        }
        return (client, stream)
    }

    func firstExit(_ stream: AsyncStream<NvimClient.Event>) async -> NvimExit? {
        for await event in stream { if case let .closed(.exited(exit)) = event { return exit } }
        return nil
    }

    @Test func attachRedrawAndQuit() async throws {
        let (client, stream) = try makeClient()
        try await client.start()

        var iterator = stream.makeAsyncIterator()
        var firstBatch: [RedrawEvent]?
        while let event = await iterator.next() {
            if case let .redraw(batch) = event {
                firstBatch = batch
                break
            }
        }
        let batch = try #require(firstBatch)
        #expect(batch.last == .flush)
        #expect(batch.contains(.gridResize(grid: 1, width: 80, height: 24)))
        #expect(batch.contains { if case .defaultColorsSet = $0 { true } else { false } })
        #expect(!batch.contains { if case .malformed = $0 { true } else { false } })

        // `:q` must end the process cleanly.
        client.input(":qa!<CR>")
        var exit: NvimExit?
        while let event = await iterator.next() {
            if case let .closed(.exited(e)) = event { exit = e }
        }
        #expect(exit?.isClean == true)
        // nvim removes its own socket on exit.
        let address = try #require(client.address)
        #expect(!FileManager.default.fileExists(atPath: address))
    }

    /// ⌘Q's keys quit from insert mode even when ":" is mapped to something else.
    @Test func confirmQuitIgnoresMappings() async throws {
        let (client, stream) = try makeClient()
        try await client.start()
        _ = try await client.rpc.request("nvim_exec_lua", [
            "vim.keymap.set({'n', 'i', 'v'}, ':', '<Nop>'); vim.cmd('startinsert')", [],
        ])
        client.input(client.quitKeys)
        let exit = try #require(await firstExit(stream))
        #expect(exit.isClean)
    }

    /// Picking Cancel at the `:confirm qa` prompt tells the client, so the
    /// app can stop waiting to quit.
    @Test func cancelledQuitIsReported() async throws {
        let (client, stream) = try makeClient()
        try await client.start()
        #expect(client.quitKeys.contains(NvimClient.quitCancelledMethod))
        _ = try await client.rpc.request("nvim_buf_set_lines", [0, 0, -1, false, ["unsaved"]])
        client.input(client.quitKeys)
        // The dialog's choices are &Yes, &No and &Cancel.
        client.input("c")

        var cancelled = false
        for await event in stream {
            if case let .notification(method, _) = event, method == NvimClient.quitCancelledMethod {
                cancelled = true
                break
            }
        }
        #expect(cancelled)
        client.terminate()
        _ = await firstExit(stream)
    }

    @Test func requestsFromNvimAlwaysGetAnswered() async throws {
        let (client, stream) = try makeClient()
        try await client.start()
        let result = try await client.rpc.request("nvim_exec_lua", [
            "local ok, err = pcall(vim.rpcrequest, ..., 'no_such_method'); return {ok, err}",
            [.int(try await channelID(client))],
        ])
        #expect(result[0] == false)
        #expect(result[1]?.stringValue?.contains("Unknown method: no_such_method") == true)
        client.terminate()
        _ = await firstExit(stream)
    }

    @Test func killNineIsReportedNotHung() async throws {
        let (client, stream) = try makeClient()
        try await client.start()
        kill(client.process!.processIdentifier, SIGKILL)
        let exit = try #require(await firstExit(stream))
        #expect(exit == NvimExit(reason: .signaled, code: SIGKILL))
        #expect(!exit.isClean)

        // Requests after the crash fail instead of hanging.
        await #expect(throws: RPCError.self) { try await client.rpc.request("nvim_get_mode") }
    }

    @Test func exitDuringStartupIsAnError() async throws {
        // Stands in for an nvim that dies before answering anything.
        let options = NvimClient.Options(executable: URL(fileURLWithPath: "/usr/bin/false"), environment: Self.environment)
        let client = try NvimClient(options: options) { _ in }
        do {
            try await client.start()
            Issue.record("start() should have thrown")
        } catch let NvimClient.StartError.exitedDuringStartup(exit) {
            // The status must be there even though stdout closes first.
            #expect(exit == NvimExit(reason: .exited, code: 1))
        }
    }

    @Test func tooOldIsRefused() async throws {
        let (client, stream) = try makeClient(allowOld: false)
        let apiInfo = try await {
            try client.process!.start()
            return try await client.rpc.request("nvim_get_api_info")
        }()
        let version = try #require(NvimVersion(apiInfo: apiInfo))
        client.terminate()
        _ = await firstExit(stream)

        let (second, secondStream) = try makeClient(allowOld: false)
        if version < NvimVersion.minimum {
            await #expect(throws: NvimClient.StartError.self) { try await second.start() }
        } else {
            try await second.start()
            second.terminate()
        }
        _ = await firstExit(secondStream)
    }

    @Test func recordingCapturesTheSession() async throws {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent("neoplex-it-\(UUID()).nvrec")
        defer { try? FileManager.default.removeItem(at: url) }
        var options = NvimClient.Options(executable: Self.nvim!, environment: Self.environment)
        options.extraArguments = ["--clean", "-n"]
        options.allowOlderNvim = true
        options.recordURL = url
        let (stream, continuation) = AsyncStream<NvimClient.Event>.makeStream()
        let client = try NvimClient(options: options) { event in
            continuation.yield(event)
            if case .closed = event { continuation.finish() }
        }
        try await client.start()
        client.input(":qa!<CR>")
        _ = await firstExit(stream)

        let entries = try Recording.read(contentsOf: url)
        let messages = try Replayer.messages(from: entries)
        #expect(messages.contains { if case .request(_, "nvim_ui_attach", _) = $0.message { true } else { false } })
        #expect(try !Replayer.redrawBatches(from: entries).isEmpty)
    }

    /// `"+` round-trips through the GUI's clipboard requests, keeping the register type.
    @Test func clipboardGoesThroughTheGUI() async throws {
        var options = NvimClient.Options(executable: Self.nvim!, environment: Self.environment)
        options.extraArguments = ["--clean", "-n"]
        options.allowOlderNvim = true
        options.installClipboard = true
        let (stream, continuation) = AsyncStream<NvimClient.Event>.makeStream()
        let client = try NvimClient(options: options) { event in
            continuation.yield(event)
            if case .closed = event { continuation.finish() }
        }
        let board = FakePasteboard()
        client.setRequestHandler { method, params, reply in
            switch method {
            case ClipboardProvider.setMethod:
                board.set(ClipboardProvider.text(lines: params[0].arrayValue!.compactMap(\.stringValue)),
                          params[1].stringValue!)
                reply(.success(.nil))
            case ClipboardProvider.getMethod:
                let (text, regtype) = board.get()
                let lines = ClipboardProvider.lines(text: text)
                reply(.success(.array([.array(lines.map { .string($0) }), .string(regtype)])))
            default:
                reply(.failure(.remote(RPCError.errorObject("Unknown method: \(method)"))))
            }
        }
        try await client.start()

        _ = try await client.rpc.request("nvim_exec_lua", [
            "vim.api.nvim_buf_set_lines(0, 0, -1, false, {'one', 'two'}); vim.cmd('normal! gg\"+yj')", [],
        ])
        #expect(board.get() == ("one\ntwo\n", "V"))

        board.set("from <another> app", "")
        let pasted = try await client.rpc.request("nvim_exec_lua", [
            "return {vim.fn.getreg('+'), vim.fn.getregtype('+')}", [],
        ])
        #expect(pasted[0]?.stringValue == "from <another> app")
        #expect(pasted[1]?.stringValue == "v")

        // Text from elsewhere ending in a newline pastes linewise.
        board.set("x\ny\n", "")
        let lines = try await client.rpc.request("nvim_exec_lua", [
            "return {vim.fn.getreg('+'), vim.fn.getregtype('+')}", [],
        ])
        #expect(lines[0]?.stringValue == "x\ny\n")
        #expect(lines[1]?.stringValue == "V")

        client.terminate()
        _ = await firstExit(stream)
    }

    /// `nvim_ui_try_resize` is answered with a `grid_resize` of the new size.
    @Test func resizeChangesTheGrid() async throws {
        let (client, stream) = try makeClient()
        try await client.start()
        client.tryResize(columns: 100, rows: 30)
        var resized = false
        for await event in stream {
            if case let .redraw(batch) = event, batch.contains(.gridResize(grid: 1, width: 100, height: 30)) {
                resized = true
                break
            }
        }
        #expect(resized)
        client.terminate()
        _ = await firstExit(stream)
    }

    /// Files opened from Finder are edited with `:drop`, even with awkward names.
    @Test func openEditsTheFiles() async throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("neoplex-open-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        let first = dir.appendingPathComponent("a b%#.txt").path
        let second = dir.appendingPathComponent("second.txt").path
        try "one".write(toFile: first, atomically: true, encoding: .utf8)
        try "two".write(toFile: second, atomically: true, encoding: .utf8)

        let (client, stream) = try makeClient()
        try await client.start()
        client.open(paths: [first, second])
        // Requests are answered in order, so this runs after the open.
        let names = try await client.rpc.request("nvim_exec_lua", [
            "return vim.tbl_map(function(b) return vim.api.nvim_buf_get_name(b) end, vim.tbl_filter(function(b) return vim.bo[b].buflisted and vim.api.nvim_buf_get_name(b) ~= '' end, vim.api.nvim_list_bufs()))",
            [],
        ])
        let opened = Set((names.arrayValue ?? []).compactMap(\.stringValue).map { URL(fileURLWithPath: $0).resolvingSymlinksInPath().path })
        #expect(opened == Set([first, second].map { URL(fileURLWithPath: $0).resolvingSymlinksInPath().path }))
        let current = try await client.rpc.request("nvim_exec_lua", ["return vim.fn.getline(1)", []])
        #expect(current.stringValue == "two")
        client.terminate()
        _ = await firstExit(stream)
    }

    /// The layout Lua reads splits the way `ScreenLayout.region` expects.
    @Test func screenLayoutOfSplits() async throws {
        let (client, stream) = try makeClient()
        try await client.start()
        client.command("vsplit | split")
        let layout = await withCheckedContinuation { continuation in
            client.screenLayout { continuation.resume(returning: $0) }
        }
        #expect(layout == MouseTests.splits)
        client.terminate()
        _ = await firstExit(stream)
    }

    /// Wheel events scroll 'mousescroll' lines each, and dragging a
    /// separator resizes the windows beside it.
    @Test func wheelAndSeparatorDrag() async throws {
        let (client, stream) = try makeClient()
        try await client.start()
        _ = try await client.rpc.request("nvim_exec_lua", ["vim.fn.setline(1, vim.fn.range(1, 200))", []])
        for _ in 0 ..< 3 { client.inputMouse(MouseInput(button: .wheel, action: .down, row: 5, col: 5)) }
        #expect(try await poll(client, "return vim.fn.line('w0')") { $0.intValue == 10 })

        _ = try await client.rpc.request("nvim_command", ["vsplit"])
        client.inputMouse(MouseInput(button: .left, action: .press, row: 5, col: 40))
        // nvim drops intermediate positions sent in a burst, so let each land.
        try await Task.sleep(for: .milliseconds(50))
        client.inputMouse(MouseInput(button: .left, action: .drag, row: 5, col: 30))
        try await Task.sleep(for: .milliseconds(50))
        client.inputMouse(MouseInput(button: .left, action: .release, row: 5, col: 30))
        #expect(try await poll(client, "return vim.api.nvim_win_get_width(vim.fn.win_getid(1))") { $0.intValue == 30 })
        client.terminate()
        _ = await firstExit(stream)
    }

    /// Runs `lua` until `done` accepts its result, for up to two seconds.
    private func poll(_ client: NvimClient, _ lua: String, until done: (MsgPackValue) -> Bool) async throws -> Bool {
        for _ in 0 ..< 100 {
            if done(try await client.rpc.request("nvim_exec_lua", [.string(lua), []])) { return true }
            try await Task.sleep(for: .milliseconds(20))
        }
        return false
    }

    private func channelID(_ client: NvimClient) async throws -> Int64 {
        try #require(try await client.rpc.request("nvim_get_api_info")[0]?.int64Value)
    }
}

private final class FakePasteboard: @unchecked Sendable {
    private let lock = NSLock()
    private var text = ""
    private var regtype = ""

    func set(_ text: String, _ regtype: String) { lock.withLock { (self.text, self.regtype) = (text, regtype) } }
    func get() -> (String, String) { lock.withLock { (text, regtype) } }
}
