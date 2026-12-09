import Foundation
import NeoplexCore

// Prints what a recorded session contains: by default, a text snapshot of
// every grid after the last flush (the format replay tests compare).

let usage = """
    usage: neoplex-replay [--every | --events | --all] <recording>

      (default) the grid snapshot after the last flush
      --every   the grid snapshot after every flush
      --events  the typed redraw events of every flush
      --all     every rpc message in both directions
    """

func fail(_ message: String? = nil) -> Never {
    if let message { FileHandle.standardError.write(Data("neoplex-replay: \(message)\n".utf8)) }
    FileHandle.standardError.write(Data((usage + "\n").utf8))
    exit(2)
}

let modes: Set = ["--all", "--events", "--every"]
let argv = Array(CommandLine.arguments.dropFirst())
let chosen = argv.filter { modes.contains($0) }
let args = argv.filter { !modes.contains($0) }

if let unknown = args.first(where: { $0.hasPrefix("--") }) { fail("unknown option \(unknown)") }
if Set(chosen).count > 1 { fail("choose one of \(chosen.joined(separator: ", "))") }
guard args.count == 1 else { fail() }

let showAll = chosen.contains("--all")
let showEvents = chosen.contains("--events")
let showEvery = chosen.contains("--every")

func ms(_ ns: UInt64) -> String { String(format: "%.3fms", Double(ns) / 1_000_000) }

do {
    let entries = try Recording.read(contentsOf: URL(fileURLWithPath: args[0]))
    if showAll {
        var connection = 0
        for m in try Replayer.messages(from: entries) {
            if m.connection != connection {
                connection = m.connection
                print("=== connection \(connection + 1)")
            }
            let arrow = m.direction == .fromNvim ? "<-" : "->"
            switch m.message {
            case let .notification("redraw", params):
                print("\(ms(m.timestamp)) \(arrow) redraw")
                for event in RedrawEvent.decode(redrawParams: params) { print("    \(event.summary)") }
            case let .notification(method, params):
                print("\(ms(m.timestamp)) \(arrow) notify \(method) \(MsgPackValue.array(params))")
            case let .request(id, method, params):
                print("\(ms(m.timestamp)) \(arrow) request #\(id) \(method) \(MsgPackValue.array(params))")
            case let .response(id, error, result):
                let body = error.isNil ? "\(result)" : "ERROR \(error)"
                print("\(ms(m.timestamp)) \(arrow) response #\(id) \(body.count > 300 ? String(body.prefix(300)) + "…" : body)")
            }
        }
    } else if showEvents {
        for (index, batch) in try Replayer.redrawBatches(from: entries).enumerated() {
            print("--- flush \(index + 1) at \(ms(batch.timestamp)), \(batch.events.count) events"
                + (batch.connection > 0 ? ", connection \(batch.connection + 1)" : ""))
            for event in batch.events { print(event.summary) }
        }
    } else {
        var model = Model()
        let batches = try Replayer.redrawBatches(from: entries)
        var connection = 0
        for (index, batch) in batches.enumerated() {
            if batch.connection != connection {
                // A reattach starts from an empty model, as the app does.
                connection = batch.connection
                model = Model()
            }
            model.apply(batch.events)
            if showEvery {
                print("--- flush \(index + 1) at \(ms(batch.timestamp))")
                print(model.textSnapshot(), terminator: "")
            }
        }
        if !showEvery { print(model.textSnapshot(), terminator: "") }
    }
} catch {
    FileHandle.standardError.write(Data("neoplex-replay: \(error)\n".utf8))
    exit(1)
}
