import Foundation
import NeoplexCore

// Prints what a recorded session contains.
//
// For now (M1) that is the typed redraw events of each flush. From M2 on
// this prints text snapshots of every grid instead.

let usage = """
    usage: neoplex-replay [--all] <recording>

      --all   print every rpc message in both directions, not only redraw batches
    """

var args = Array(CommandLine.arguments.dropFirst())
let showAll = args.contains("--all")
args.removeAll { $0 == "--all" }

guard args.count == 1 else {
    FileHandle.standardError.write(Data((usage + "\n").utf8))
    exit(2)
}

func ms(_ ns: UInt64) -> String { String(format: "%.3fms", Double(ns) / 1_000_000) }

do {
    let entries = try Recording.read(contentsOf: URL(fileURLWithPath: args[0]))
    if showAll {
        for m in try Replayer.messages(from: entries) {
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
    } else {
        for (index, batch) in try Replayer.redrawBatches(from: entries).enumerated() {
            print("--- flush \(index + 1) at \(ms(batch.timestamp)), \(batch.events.count) events")
            for event in batch.events { print(event.summary) }
        }
    }
} catch {
    FileHandle.standardError.write(Data("neoplex-replay: \(error)\n".utf8))
    exit(1)
}
