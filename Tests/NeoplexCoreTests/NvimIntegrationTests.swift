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
            if case .exited = event { continuation.finish() }
        }
        return (client, stream)
    }

    func firstExit(_ stream: AsyncStream<NvimClient.Event>) async -> NvimExit? {
        for await event in stream { if case let .exited(exit) = event { return exit } }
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
            if case let .exited(e) = event { exit = e }
        }
        #expect(exit?.isClean == true)
        #expect(!FileManager.default.fileExists(atPath: client.options.socketPath))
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
        kill(client.process.processIdentifier, SIGKILL)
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
            try client.process.start()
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
            if case .exited = event { continuation.finish() }
        }
        try await client.start()
        client.input(":qa!<CR>")
        _ = await firstExit(stream)

        let entries = try Recording.read(contentsOf: url)
        let messages = try Replayer.messages(from: entries)
        #expect(messages.contains { if case .request(_, "nvim_ui_attach", _) = $0.message { true } else { false } })
        #expect(try !Replayer.redrawBatches(from: entries).isEmpty)
    }

    private func channelID(_ client: NvimClient) async throws -> Int64 {
        try #require(try await client.rpc.request("nvim_get_api_info")[0]?.int64Value)
    }
}
