import Foundation
import os

/// Logs to the unified log, and to stderr so a terminal launch shows it too.
enum Log {
    private static let logger = Logger(subsystem: "dev.neoplex", category: "app")

    static func info(_ message: String) {
        logger.info("\(message, privacy: .public)")
        FileHandle.standardError.write(Data("neoplex: \(message)\n".utf8))
    }

    static func error(_ message: String) {
        logger.error("\(message, privacy: .public)")
        FileHandle.standardError.write(Data("neoplex: error: \(message)\n".utf8))
    }

    /// Redraw events go to stdout, so they can be piped apart from the log.
    static func event(_ message: String) {
        print(message)
        fflush(stdout)
    }
}
