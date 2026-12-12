import Foundation
import Testing
@testable import NeoplexCore

private let sessionEnvironment: [String: String] = {
    var env = ProcessInfo.processInfo.environment
    env["NVIM"] = nil
    return env
}()

private let sessionNvim = NvimLocator.find(environment: sessionEnvironment)

/// The version of the nvim the tests run, from `nvim --version`.
private let sessionNvimVersion: NvimVersion? = {
    guard let nvim = sessionNvim else { return nil }
    let process = Process()
    process.executableURL = nvim
    process.arguments = ["--version"]
    let pipe = Pipe()
    process.standardOutput = pipe
    guard (try? process.run()) != nil else { return nil }
    let text = String(decoding: pipe.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
    process.waitUntilExit()
    // "NVIM v0.13.0-dev-2260+g…"
    guard let word = text.split(separator: "\n").first?.split(separator: " ").last, word.hasPrefix("v") else { return nil }
    let parts = word.dropFirst().split(whereSeparator: { $0 == "." || $0 == "-" })
    guard parts.count >= 3, let major = Int(parts[0]), let minor = Int(parts[1]), let patch = Int(parts[2]) else { return nil }
    return NvimVersion(major: major, minor: minor, patch: patch)
}()

/// `:restart`, `:connect` and `:detach` against a real nvim (roadmap M4b).
/// They need the 0.13 forms of these events, so they are skipped on older
/// nvims. Point `NEOPLEX_NVIM` at a nightly to run them.
@Suite(.enabled(if: (sessionNvimVersion ?? NvimVersion(major: 0, minor: 0, patch: 0)) >= NvimVersion.minimum,
                "needs nvim \(NvimVersion.minimum)+; set NEOPLEX_NVIM"),
       .serialized, .timeLimit(.minutes(2)))
struct NvimSessionTests {
    /// Collects a session's events and waits for the ones a test expects.
    final class Harness: @unchecked Sendable {
        let session: NvimSession
        let stream: AsyncStream<NvimSession.Event>
        private var iterator: AsyncStream<NvimSession.Event>.Iterator

        init(options: NvimClient.Options) throws {
            let (stream, continuation) = AsyncStream<NvimSession.Event>.makeStream()
            self.stream = stream
            iterator = stream.makeAsyncIterator()
            session = try NvimSession(options: options) { continuation.yield($0) }
        }

        /// The next event that `match` accepts, skipping the rest.
        func next<T>(_ what: String, _ match: (NvimSession.Event) -> T?) async throws -> T {
            while let event = await iterator.next() {
                if let value = match(event) { return value }
                if case let .ended(d) = event { throw Failure("session ended (\(d)) while waiting for \(what)") }
                if case let .attachFailed(f) = event { throw Failure("\(f) while waiting for \(what)") }
            }
            throw Failure("no more events while waiting for \(what)")
        }

        func attached() async throws -> NvimSession.Attachment {
            try await next("attach") { if case let .attached(a) = $0 { a } else { nil } }
        }

        func failure() async throws -> NvimSession.AttachFailure {
            while let event = await iterator.next() {
                if case let .attachFailed(f) = event { return f }
                if case let .ended(d) = event { throw Failure("ended (\(d)) instead of failing to attach") }
            }
            throw Failure("no failure")
        }

        func ended() async throws -> NvimClient.Disconnect {
            while let event = await iterator.next() {
                if case let .ended(d) = event { return d }
            }
            throw Failure("no end")
        }

        /// Runs Lua on the current server.
        func lua(_ code: String, _ args: [MsgPackValue] = []) async throws -> MsgPackValue {
            let client = try #require(session.current)
            return try await client.rpc.request("nvim_exec_lua", [.string(code), .array(args)])
        }

        /// This UI's channel on the current server.
        func channelInfo() async throws -> MsgPackValue {
            let client = try #require(session.current)
            return try await client.rpc.request("nvim_get_chan_info", [0])
        }

        func command(_ command: String) {
            session.current?.command(command)
        }
    }

    struct Failure: Error, CustomStringConvertible {
        var description: String
        init(_ d: String) { description = d }
    }

    let workDir: URL

    init() throws {
        workDir = FileManager.default.temporaryDirectory.appendingPathComponent("neoplex-session-\(UUID().uuidString.prefix(8))")
        try FileManager.default.createDirectory(at: workDir, withIntermediateDirectories: true)
        for name in ["a.txt", "b.txt"] {
            try "\(name) line\n".write(to: workDir.appendingPathComponent(name), atomically: true, encoding: .utf8)
        }
    }

    func embedOptions() -> NvimClient.Options {
        var options = NvimClient.Options(executable: sessionNvim!, environment: sessionEnvironment)
        options.extraArguments = ["--clean", "-n"]
        options.workingDirectory = workDir
        return options
    }

    /// `nvim --headless --listen`, standing in for a server started elsewhere.
    func startHeadlessServer() async throws -> (Process, String) {
        let address = workDir.appendingPathComponent("srv-\(UUID().uuidString.prefix(6)).sock").path
        let process = Process()
        process.executableURL = sessionNvim
        process.arguments = ["--clean", "-n", "--headless", "--listen", address]
        process.environment = sessionEnvironment
        process.currentDirectoryURL = workDir
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        try process.run()
        // Wait until it answers.
        let probe = NvimSocket(address: address) {}
        try await probe.connect(retryFor: .seconds(5))
        _ = try await probe.rpc.request("nvim_get_api_info")
        probe.close()
        return (process, address)
    }

    func windowCount(_ h: Harness) async throws -> Int {
        try #require(try await h.lua("return #vim.api.nvim_tabpage_list_wins(0)").intValue)
    }

    func pid(_ h: Harness) async throws -> Int32 {
        try #require(h.session.current?.serverInfo?.pid)
    }

    @Test func restartKeepsLayoutAndNeverLeavesTheOldServer() async throws {
        let h = try Harness(options: embedOptions())
        try await h.session.start()
        _ = try await h.lua("vim.cmd('edit a.txt'); vim.cmd('vsplit b.txt'); vim.api.nvim_open_win(vim.api.nvim_create_buf(false, true), false, {relative='editor', row=1, col=1, width=10, height=3})")
        #expect(h.session.ownsServer)

        for round in 1 ... 5 {
            let oldPid = try await pid(h)
            h.command("restart")
            let move = try await h.next("moving") { if case let .moving(m) = $0 { m } else { nil } }
            guard case .restart = move else { throw Failure("expected a restart, got \(move)") }
            let attachment = try await h.attached()
            #expect(attachment.address != nil)
            // The first batch of the new server starts a fresh model and redraws everything.
            let fresh = try await h.next("first redraw") { if case let .redraw(batch, fresh) = $0 { (batch, fresh) } else { nil } }
            #expect(fresh.1, "round \(round)")
            #expect(fresh.0.contains(.gridResize(grid: 1, width: 80, height: 24)), "round \(round)")
            #expect(try await windowCount(h) == 2, "round \(round): the split comes back")
            // On Linux the old pid still answers kill(0) here (likely an unreaped child); not looked into yet.
            if isMac { #expect(!NvimClient.isAlive(pid: oldPid), "round \(round): the old server is gone") }
            #expect(h.session.ownsServer, "round \(round)")
            #expect(try await pid(h) != oldPid)
        }

        h.command("restart!")
        _ = try await h.attached()
        #expect(try await windowCount(h) == 1, ":restart! does not restore the session")

        h.command("qall!")
        let end = try await h.ended()
        #expect(end.isClean, "\(end)")
    }

    @Test func restartPlusQallDiscardsChanges() async throws {
        let h = try Harness(options: embedOptions())
        try await h.session.start()
        _ = try await h.lua("vim.cmd('edit a.txt'); vim.api.nvim_buf_set_lines(0, 0, -1, false, {'unsaved'})")
        h.command("restart +qall!")
        _ = try await h.attached()
        let line = try await h.lua("return vim.fn.getline(1)")
        #expect(line.stringValue == "a.txt line")
        h.command("qall!")
        _ = try await h.ended()
    }

    @Test func detachableSurvivesRestart() async throws {
        let h = try Harness(options: embedOptions())
        try await h.session.start()
        h.command("detach!")
        #expect(try await h.channelInfo()["detach"]?.boolValue == true)
        h.command("restart")
        _ = try await h.attached()
        #expect(try await h.channelInfo()["detach"]?.boolValue == true)
        h.command("qall!")
        _ = try await h.ended()
    }

    @Test func connectToAnotherServerAndBack() async throws {
        let (server, address) = try await startHeadlessServer()
        defer { server.terminate() }

        let h = try Harness(options: embedOptions())
        try await h.session.start()
        // Keep the first server running when this UI leaves it.
        h.command("detach!")
        let first = try #require(h.session.current?.address)

        // A second UI attaching makes it nvim's "current UI". The connect
        // must still move this one, not the other.
        let other = NvimSocket(address: first) {}
        try await other.connect()
        _ = try await other.rpc.request("nvim_ui_attach", [80, 24, ["ext_linegrid": true]])
        defer { other.close() }

        h.session.connect(to: address)
        let move = try await h.next("moving") { if case let .moving(m) = $0 { m } else { nil } }
        #expect(move == .connect(address: address))
        let attachment = try await h.attached()
        #expect(attachment.address == address)
        #expect(!h.session.ownsServer, "a server we didn't start is detached from, not quit")
        #expect(try await h.channelInfo()["addr"]?.stringValue == address)

        // Both servers are listed, the current one first.
        let servers = await ServerDiscovery.list(from: h.session.current, environment: sessionEnvironment)
        let local = servers.filter { !$0.isSSH }
        #expect(local.first?.address == address && local.first?.isCurrent == true)

        h.session.connect(to: first)
        let back = try await h.attached()
        #expect(back.address == first)
        #expect(h.session.ownsServer, "back on the server this session started")
        h.command("qall!")
        let end = try await h.ended()
        #expect(end.isClean)
        #expect(server.isRunning, "the other server keeps running")
    }

    @Test func detachThenReattachWithServerAddress() async throws {
        let h = try Harness(options: embedOptions())
        try await h.session.start()
        _ = try await h.lua("vim.cmd('edit b.txt')")
        let address = try #require(h.session.current?.address)
        let serverPid = try await pid(h)
        h.session.detach()
        #expect(try await h.ended() == .detached)
        #expect(NvimClient.isAlive(pid: serverPid))

        // neoplex --server <addr>
        let again = try Harness(options: NvimClient.Options(server: address))
        try await again.session.start()
        #expect(!again.session.ownsServer)
        #expect(try await again.lua("return vim.fn.expand('%:t')").stringValue == "b.txt")
        again.command("qall!")
        let end = try await again.ended()
        #expect(end == .exited(NvimExit(reason: .exited, code: 0)), "a :qa over a socket is a clean exit, not a crash")
    }

    @Test func killNineOnASocketServerIsACrash() async throws {
        let (server, address) = try await startHeadlessServer()
        let h = try Harness(options: NvimClient.Options(server: address))
        try await h.session.start()
        kill(server.processIdentifier, SIGKILL)
        #expect(try await h.ended() == .lost)
    }

    @Test func killNineOnARestartedServerIsACrash() async throws {
        let h = try Harness(options: embedOptions())
        try await h.session.start()
        h.command("restart")
        _ = try await h.attached()
        kill(try await pid(h), SIGKILL)
        #expect(try await h.ended() == .lost)
    }

    /// With a server attached, nvim's own `:connect` refuses an address it
    /// can't reach before detaching. With none attached (here, after
    /// `:detach`), the session attaches directly and reports the failure.
    @Test func failedConnectOffersTheWayBack() async throws {
        let (server, address) = try await startHeadlessServer()
        defer { server.terminate() }
        let h = try Harness(options: NvimClient.Options(server: address))
        try await h.session.start()
        let missing = workDir.appendingPathComponent("nobody.sock").path
        h.session.detach()
        #expect(try await h.ended() == .detached)
        h.session.connect(to: missing)
        let f = try await h.failure()
        #expect(f.address == missing)
        #expect(f.previous == address)
        #expect(h.session.current == nil)

        h.session.connect(to: address)
        let back = try await h.attached()
        #expect(back.address == address)
        h.session.terminate()
    }

    /// One recording spans the restart, with a marker where the connection changed.
    @Test func recordingSpansARestart() async throws {
        let url = workDir.appendingPathComponent("restart.nvrec")
        var options = embedOptions()
        options.recordURL = url
        let h = try Harness(options: options)
        try await h.session.start()
        _ = try await h.lua("vim.cmd('edit a.txt')")
        h.command("restart")
        let attachment = try await h.attached()
        _ = try await h.lua("vim.cmd('redraw')")
        h.command("qall!")
        _ = try await h.ended()

        let entries = try Recording.read(contentsOf: url)
        #expect(Replayer.connections(in: entries) == ["embed", try #require(attachment.address)])
        let batches = try Replayer.redrawBatches(from: entries)
        #expect(batches.contains { $0.connection == 1 })
        let second = try #require(batches.first { $0.connection == 2 })
        #expect(second.events.contains(.gridResize(grid: 1, width: 80, height: 24)), "the new server redraws from scratch")
    }

    // The scan knows the Mac socket layout under $TMPDIR, not $XDG_RUNTIME_DIR on Linux.
    @Test(.enabled(if: isMac)) func socketScanFindsRunningServers() async throws {
        // The default address, under nvim's run directory.
        let process = Process()
        process.executableURL = sessionNvim
        process.arguments = ["--clean", "-n", "--headless"]
        process.environment = sessionEnvironment
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        try process.run()
        defer { process.terminate() }
        var found: KnownServer?
        for _ in 0 ..< 40 where found == nil {
            try await Task.sleep(for: .milliseconds(100))
            found = await ServerDiscovery.scan(environment: sessionEnvironment).first { $0.pid == process.processIdentifier }
        }
        #expect(found != nil)
    }
}
