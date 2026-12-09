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
    private let exitState = ExitState()
    private let writeState = WriteState()

    /// - Parameters:
    ///   - onExit: called once, on the write queue, after the process ends,
    ///     the rpc connection is closed and every queued write has run.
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
        let writeState = writeState
        rpc = RPCConnection { [recorder] bytes in
            queue.async {
                // Once stdin is closed its descriptor number can belong to another
                // file, so a late write (a reply nvim no longer waits for) must not run.
                guard !writeState.stdinClosed else { return }
                recorder?.record(.toNvim, bytes)
                NvimProcess.writeAll(fd: stdinFD, bytes)
            }
        }
    }

    public var processIdentifier: Int32 { process.processIdentifier }

    public func start() throws {
        // A write to a pipe whose reader died must fail with EPIPE, not kill the app.
        NvimProcess.disableSIGPIPE(fd: stdinPipe.fileHandleForWriting.fileDescriptor)

        let exitGroup = DispatchGroup()
        exitGroup.enter()  // stdout reaches EOF
        exitGroup.enter()  // process terminates

        let exitState = exitState
        process.terminationHandler = { p in
            exitState.set(NvimExit(reason: p.terminationReason == .uncaughtSignal ? .signaled : .exited,
                                   code: p.terminationStatus))
            exitGroup.leave()
        }
        // Process closes the parent's copies of the child's pipe ends after
        // launch, so stdout reaches EOF once nvim is gone.
        try process.run()

        let stdoutFD = stdoutPipe.fileHandleForReading.fileDescriptor
        let rpc = rpc
        let recorder = recorder
        let process = process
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
                    // Nobody reads stdout after this, so nvim would block on a full
                    // pipe and never exit. Kill it so the exit path runs.
                    if process.isRunning { kill(process.processIdentifier, SIGKILL) }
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
        let writeState = writeState
        // Close stdin on the write queue, after every queued write. Closing it
        // elsewhere could let a pending write hit a reused descriptor number.
        exitGroup.notify(queue: writeQueue) { [stdinPipe] in
            writeState.stdinClosed = true
            try? stdinPipe.fileHandleForWriting.close()
            onExit(exitState.exit ?? NvimExit(reason: .exited, code: -1))
        }
    }

    /// Waits until the process has ended and returns how it ended.
    public func waitForExit() async -> NvimExit {
        await exitState.wait()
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

    private static func disableSIGPIPE(fd: Int32) {
        #if canImport(Darwin)
        // Per descriptor, so the rest of the app keeps its own SIGPIPE handling.
        _ = fcntl(fd, F_SETNOSIGPIPE, 1)
        #else
        signal(SIGPIPE, SIG_IGN)
        #endif
    }

    /// Whether stdin is closed. Only touched on the write queue.
    private final class WriteState: @unchecked Sendable {
        var stdinClosed = false
    }

    /// The exit status, set once from the termination handler and read from any thread.
    private final class ExitState: @unchecked Sendable {
        private let lock = NSLock()
        private var value: NvimExit?
        private var waiters: [CheckedContinuation<NvimExit, Never>] = []

        var exit: NvimExit? { lock.withLock { value } }

        func set(_ exit: NvimExit) {
            let waiting = lock.withLock {
                value = exit
                defer { waiters = [] }
                return waiters
            }
            for waiter in waiting { waiter.resume(returning: exit) }
        }

        func wait() async -> NvimExit {
            await withCheckedContinuation { continuation in
                let ready: NvimExit? = lock.withLock {
                    if let value { return value }
                    waiters.append(continuation)
                    return nil
                }
                if let ready { continuation.resume(returning: ready) }
            }
        }
    }
}
