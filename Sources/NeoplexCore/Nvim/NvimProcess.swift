import Foundation

#if canImport(Darwin)
import Darwin
#elseif canImport(Glibc)
import Glibc
#endif

/// How an nvim process ended.
public struct NvimExit: Sendable, Equatable, CustomStringConvertible {
    public enum Reason: Sendable { case exited, signaled }

    public var reason: Reason
    /// The exit status, or the signal number when `reason` is `.signaled`.
    public var code: Int32

    /// True for a normal `:q` / `:qa`. `:cq` exits with a non-zero code.
    public var isClean: Bool { reason == .exited && code == 0 }

    public var description: String {
        switch reason {
        case .exited: return "exited with status \(code)"
        case .signaled: return "killed by signal \(code)\(code == SIGKILL ? " (SIGKILL)" : code == SIGSEGV ? " (SIGSEGV)" : "")"
        }
    }
}

/// One `nvim --embed` child process, with its stdio wired to an RPCConnection.
///
/// Reads stdout on a dedicated thread and writes stdin on a serial queue, so
/// neither direction can block the other or the main thread.
public final class NvimProcess: @unchecked Sendable {
    public let rpc: RPCConnection
    public let process = Process()

    private let stdinPipe = Pipe()
    private let stdoutPipe = Pipe()
    private let stderrPipe = Pipe()
    private let writeQueue = DispatchQueue(label: "neoplex.nvim.write")
    private let recorder: RecordingWriter?
    private let onExit: @Sendable (NvimExit) -> Void
    private let onStderr: @Sendable (String) -> Void

    /// - Parameters:
    ///   - onExit: called once, on an arbitrary thread, after the process ends
    ///     and the rpc connection is closed.
    ///   - onStderr: called with each line nvim writes to stderr.
    public init(
        executable: URL,
        arguments: [String],
        environment: [String: String],
        workingDirectory: URL?,
        recorder: RecordingWriter? = nil,
        onStderr: @escaping @Sendable (String) -> Void,
        onExit: @escaping @Sendable (NvimExit) -> Void
    ) {
        self.recorder = recorder
        self.onExit = onExit
        self.onStderr = onStderr

        process.executableURL = executable
        process.arguments = arguments
        process.environment = environment
        if let workingDirectory { process.currentDirectoryURL = workingDirectory }
        process.standardInput = stdinPipe
        process.standardOutput = stdoutPipe
        process.standardError = stderrPipe

        let stdinFD = stdinPipe.fileHandleForWriting.fileDescriptor
        let queue = writeQueue
        rpc = RPCConnection { [recorder] bytes in
            queue.async {
                recorder?.record(.toNvim, bytes)
                NvimProcess.writeAll(fd: stdinFD, bytes)
            }
        }
    }

    public var processIdentifier: Int32 { process.processIdentifier }

    public func start() throws {
        // A write to a pipe whose reader died must fail with EPIPE, not kill the app.
        signal(SIGPIPE, SIG_IGN)

        let exitGroup = DispatchGroup()
        exitGroup.enter()  // stdout reaches EOF
        exitGroup.enter()  // process terminates

        let status = StatusBox()
        process.terminationHandler = { p in
            status.exit = NvimExit(reason: p.terminationReason == .uncaughtSignal ? .signaled : .exited,
                                   code: p.terminationStatus)
            exitGroup.leave()
        }
        // Process closes the parent's copies of the child's pipe ends after
        // launch, so stdout reaches EOF once nvim is gone.
        try process.run()

        let stdoutFD = stdoutPipe.fileHandleForReading.fileDescriptor
        let rpc = rpc
        let recorder = recorder
        let reader = Thread {
            var buffer = [UInt8](repeating: 0, count: 64 * 1024)
            while true {
                let n = buffer.withUnsafeMutableBytes { read(stdoutFD, $0.baseAddress, $0.count) }
                if n < 0 && errno == EINTR { continue }
                if n <= 0 { break }
                let chunk = Array(buffer[0 ..< n])
                recorder?.record(.fromNvim, chunk)
                do {
                    try rpc.receive(chunk)
                } catch {
                    FileHandle.standardError.write(Data("neoplex: \(error); dropping connection\n".utf8))
                    break
                }
            }
            rpc.close()
            exitGroup.leave()
        }
        reader.name = "neoplex.nvim.read"
        // Decoding recurses per nesting level; give it room beyond the 512 KB default.
        reader.stackSize = 4 << 20
        reader.start()

        let onStderr = onStderr
        let stderrThread = Thread { [stderrPipe] in
            let handle = stderrPipe.fileHandleForReading
            var pending = Data()
            while true {
                let data = handle.availableData
                if data.isEmpty { break }
                pending.append(data)
                while let newline = pending.firstIndex(of: 0x0A) {
                    onStderr(String(decoding: pending[pending.startIndex ..< newline], as: UTF8.self))
                    pending.removeSubrange(pending.startIndex ... newline)
                }
            }
            if !pending.isEmpty { onStderr(String(decoding: pending, as: UTF8.self)) }
        }
        stderrThread.name = "neoplex.nvim.stderr"
        stderrThread.start()

        let onExit = onExit
        exitGroup.notify(queue: .global()) { [stdinPipe] in
            try? stdinPipe.fileHandleForWriting.close()
            onExit(status.exit ?? NvimExit(reason: .exited, code: -1))
        }
    }

    /// Asks nvim to stop with SIGTERM.
    public func terminate() {
        if process.isRunning { process.terminate() }
    }

    private static func writeAll(fd: Int32, _ bytes: [UInt8]) {
        bytes.withUnsafeBytes { raw in
            var offset = 0
            while offset < raw.count {
                let n = write(fd, raw.baseAddress! + offset, raw.count - offset)
                if n < 0 {
                    if errno == EINTR { continue }
                    return  // EPIPE or EBADF: nvim is gone, and the exit path reports it.
                }
                offset += n
            }
        }
    }

    private final class StatusBox: @unchecked Sendable {
        var exit: NvimExit?
    }
}
