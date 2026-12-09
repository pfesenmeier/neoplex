import Foundation
import Testing
@testable import NeoplexCore

/// Captures what a connection sends, decoded back into messages.
final class SentMessages: @unchecked Sendable {
    private let lock = NSLock()
    private var bytes: [UInt8] = []

    func append(_ chunk: [UInt8]) { lock.withLock { bytes += chunk } }

    var messages: [RPCMessage] {
        var decoder = MsgPackDecoder(bytes: lock.withLock { bytes })
        var out: [RPCMessage] = []
        while !decoder.isAtEnd, let value = try? decoder.next() { out.append(try! RPCMessage(value)) }
        return out
    }
}

final class ResultBox: @unchecked Sendable {
    var results: [UInt32: Result<MsgPackValue, RPCError>] = [:]
}

final class HeldReply: @unchecked Sendable {
    var reply: RPCConnection.Reply?
}

struct RPCTests {
    func makeConnection() -> (RPCConnection, SentMessages) {
        let sent = SentMessages()
        return (RPCConnection { sent.append($0) }, sent)
    }

    @Test func responsesMatchRequestsOutOfOrder() throws {
        let (rpc, sent) = makeConnection()
        let box = ResultBox()
        rpc.request("a") { box.results[1] = $0 }
        rpc.request("b", [1, 2]) { box.results[2] = $0 }
        #expect(sent.messages == [
            .request(id: 1, method: "a", params: []),
            .request(id: 2, method: "b", params: [1, 2]),
        ])

        try rpc.receive(RPCMessage.response(id: 2, error: nil, result: "two").encoded)
        try rpc.receive(RPCMessage.response(id: 1, error: [0, "boom"], result: nil).encoded)

        #expect(try box.results[2]?.get() == "two")
        guard case let .failure(.remote(error))? = box.results[1] else {
            Issue.record("expected a remote error")
            return
        }
        #expect(error == [0, "boom"])
    }

    @Test func unknownRequestsGetAnErrorReply() throws {
        let (rpc, sent) = makeConnection()
        try rpc.receive(RPCMessage.request(id: 7, method: "nope", params: []).encoded)
        guard case let .response(id, error, result)? = sent.messages.first else {
            Issue.record("no response sent")
            return
        }
        #expect(id == 7)
        #expect(result == nil)
        #expect(error[1]?.stringValue == "Unknown method: nope")
    }

    @Test func requestHandlerReplies() throws {
        let (rpc, sent) = makeConnection()
        rpc.setRequestHandler { method, params, reply in
            reply(.success(.string(method + "!" + (params.first?.stringValue ?? ""))))
        }
        try rpc.receive(RPCMessage.request(id: 3, method: "echo", params: ["x"]).encoded)
        #expect(sent.messages == [.response(id: 3, error: nil, result: "echo!x")])
    }

    @Test func notificationsAreDelivered() throws {
        let (rpc, _) = makeConnection()
        let box = ResultBox()
        rpc.setNotificationHandler { method, params in box.results[0] = .success([.string(method), .array(params)]) }
        // Split the message across two reads.
        let bytes = RPCMessage.notification(method: "redraw", params: [["flush", []]]).encoded
        try rpc.receive(bytes.prefix(3))
        #expect(box.results.isEmpty)
        try rpc.receive(bytes.dropFirst(3))
        #expect(try box.results[0]?.get() == ["redraw", [["flush", []]]])
    }

    @Test func closeFailsPendingAndLaterRequests() {
        let (rpc, _) = makeConnection()
        let box = ResultBox()
        rpc.request("a") { box.results[1] = $0 }
        rpc.close()
        rpc.request("b") { box.results[2] = $0 }
        for id: UInt32 in [1, 2] {
            guard case .failure(.connectionClosed)? = box.results[id] else {
                Issue.record("request \(id) did not fail with connectionClosed")
                continue
            }
        }
    }

    /// A reply that arrives after the connection closed is dropped, so it
    /// can't be written to a descriptor that now belongs to something else.
    @Test func replyAfterCloseIsNotSent() throws {
        let (rpc, sent) = makeConnection()
        let held = HeldReply()
        rpc.setRequestHandler { _, _, reply in held.reply = reply }
        try rpc.receive(RPCMessage.request(id: 7, method: "slow", params: []).encoded)
        rpc.close()
        held.reply?(.success(.nil))
        #expect(sent.messages.isEmpty)
    }

    @Test func corruptStreamThrows() {
        let (rpc, _) = makeConnection()
        #expect(throws: RPCError.self) { try rpc.receive([0xC1]) }
    }

    @Test func malformedRequestStillGetsAnswered() throws {
        let (rpc, sent) = makeConnection()
        // A request whose params are not an array.
        try rpc.receive(MsgPackEncoder.encode([0, 9, "m", "not-an-array"]))
        guard case let .response(id, error, _)? = sent.messages.first else {
            Issue.record("no response sent")
            return
        }
        #expect(id == 9)
        #expect(!error.isNil)
    }

    @Test func asyncRequest() async throws {
        let sent = SentMessages()
        let holder = ConnectionHolder()
        let rpc = RPCConnection { bytes in
            sent.append(bytes)
            // Answer every request right away, from another thread.
            if case let .request(id, _, params)? = try? RPCMessage(MsgPackDecoder.decode(bytes)) {
                DispatchQueue.global().async {
                    try? holder.connection?.receive(RPCMessage.response(id: id, error: nil, result: .array(params)).encoded)
                }
            }
        }
        holder.connection = rpc
        #expect(try await rpc.request("x", [42]) == [42])
    }

    final class ConnectionHolder: @unchecked Sendable {
        var connection: RPCConnection?
    }
}
