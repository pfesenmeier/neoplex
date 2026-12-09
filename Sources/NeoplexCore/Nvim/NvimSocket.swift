import Foundation

#if canImport(Darwin)
import Darwin
#elseif canImport(Glibc)
import Glibc
#endif

/// A connection to a running nvim server over its `--listen` address: a
/// Unix socket path, or `host:port` for TCP.
///
/// Like `NvimProcess`, reads on a dedicated thread and writes on a serial
/// queue, so neither direction can block the other or the main thread.
public final class NvimSocket: @unchecked Sendable {
    public struct ConnectError: Error, CustomStringConvertible {
        public var address: String
        public var code: Int32
        public var message: String?

        /// Errors that mean "not listening yet" rather than "not there".
        var isRetryable: Bool { [ENOENT, ECONNREFUSED, EAGAIN, ECONNRESET].contains(code) }

        public var description: String {
            "could not connect to \(address): " + (message ?? String(cString: strerror(code)))
        }
    }

    public let address: String
    public let rpc: RPCConnection

    private let writeQueue = DispatchQueue(label: "neoplex.socket.write")
    private let recorder: RecordingWriter?
    private let onClose: @Sendable () -> Void
    private let state = SocketState()

    /// - Parameter onClose: called once, on the write queue, after the
    ///   other side closed the connection (or `close()` was called) and
    ///   every queued write has run.
    public init(address: String, recorder: RecordingWriter? = nil, onClose: @escaping @Sendable () -> Void) {
        self.address = address
        self.recorder = recorder
        self.onClose = onClose
        let state = state
        let queue = writeQueue
        rpc = RPCConnection { [recorder] bytes in
            queue.async {
                // After close the descriptor number can belong to another file.
                guard state.fd >= 0 else { return }
                recorder?.record(.toNvim, bytes)
                NvimSocket.writeAll(fd: state.fd, bytes)
            }
        }
    }

    /// Connects, retrying "not listening yet" errors until `retryFor` has
    /// passed. A server that was just started (`:restart`) may not have
    /// created its socket yet, or may refuse connections while it starts.
    public func connect(retryFor: Duration = .zero) async throws {
        let deadline = ContinuousClock.now + retryFor
        while true {
            do {
                let fd = try Self.open(address)
                writeQueue.sync { state.fd = fd }
                startReading(fd: fd)
                return
            } catch let error as ConnectError where error.isRetryable && ContinuousClock.now < deadline {
                try await Task.sleep(for: .milliseconds(50))
            }
        }
    }

    /// Closes the connection. `onClose` runs once the reader has stopped.
    public func close() {
        writeQueue.async { [state] in
            guard state.fd >= 0, !state.shutDown else { return }
            state.shutDown = true
            // Wakes the reader with EOF; the descriptor is closed after it stops.
            shutdown(state.fd, Int32(SHUT_RDWR))
        }
    }

    private func startReading(fd: Int32) {
        let rpc = rpc
        let recorder = recorder
        let queue = writeQueue
        let state = state
        let onClose = onClose
        let reader = Thread {
            var buffer = [UInt8](repeating: 0, count: 64 * 1024)
            while true {
                let n = buffer.withUnsafeMutableBytes { read(fd, $0.baseAddress, $0.count) }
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
            // Close on the write queue, after every queued write.
            queue.async {
                cClose(state.fd)
                state.fd = -1
                onClose()
            }
        }
        reader.name = "neoplex.socket.read"
        reader.stackSize = 4 << 20
        reader.start()
    }

    /// Opens a connected socket to a Unix path or `host:port`.
    static func open(_ address: String) throws -> Int32 {
        if let (host, port) = tcpAddress(address) {
            return try openTCP(address: address, host: host, port: port)
        }
        var addr = sockaddr_un()
        addr.sun_family = sa_family_t(AF_UNIX)
        let path = Array(address.utf8)
        let capacity = MemoryLayout.size(ofValue: addr.sun_path)
        guard path.count < capacity else {
            throw ConnectError(address: address, code: ENAMETOOLONG, message: "socket path is too long")
        }
        withUnsafeMutableBytes(of: &addr.sun_path) { raw in
            raw.copyBytes(from: path)
            raw[path.count] = 0
        }
        #if canImport(Darwin)
        addr.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
        #endif
        let fd = socket(AF_UNIX, streamType, 0)
        guard fd >= 0 else { throw ConnectError(address: address, code: errno) }
        let result = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                cConnect(fd, $0, socklen_t(MemoryLayout<sockaddr_un>.size))
            }
        }
        guard result == 0 else {
            let code = errno
            cClose(fd)
            throw ConnectError(address: address, code: code)
        }
        disableSIGPIPE(fd)
        return fd
    }

    /// `host:port` when the address is a TCP one. Paths contain a slash.
    static func tcpAddress(_ address: String) -> (String, String)? {
        guard !address.contains("/"), let colon = address.lastIndex(of: ":") else { return nil }
        let port = address[address.index(after: colon)...]
        guard !port.isEmpty, port.allSatisfy(\.isNumber) else { return nil }
        var host = String(address[..<colon])
        if host.hasPrefix("["), host.hasSuffix("]") { host = String(host.dropFirst().dropLast()) }
        return (host.isEmpty ? "localhost" : host, String(port))
    }

    private static func openTCP(address: String, host: String, port: String) throws -> Int32 {
        var hints = addrinfo()
        hints.ai_socktype = streamType
        var list: UnsafeMutablePointer<addrinfo>?
        let status = getaddrinfo(host, port, &hints, &list)
        guard status == 0, let first = list else {
            throw ConnectError(address: address, code: EHOSTUNREACH, message: String(cString: gai_strerror(status)))
        }
        defer { freeaddrinfo(first) }
        var lastError = ECONNREFUSED
        var info: UnsafeMutablePointer<addrinfo>? = first
        while let current = info {
            let fd = socket(current.pointee.ai_family, current.pointee.ai_socktype, current.pointee.ai_protocol)
            if fd >= 0 {
                if cConnect(fd, current.pointee.ai_addr, current.pointee.ai_addrlen) == 0 {
                    disableSIGPIPE(fd)
                    return fd
                }
                lastError = errno
                cClose(fd)
            }
            info = current.pointee.ai_next
        }
        throw ConnectError(address: address, code: lastError)
    }

    private static func writeAll(fd: Int32, _ bytes: [UInt8]) {
        bytes.withUnsafeBytes { raw in
            var offset = 0
            while offset < raw.count {
                let n = send(fd, raw.baseAddress! + offset, raw.count - offset, sendFlags)
                if n < 0 {
                    if errno == EINTR { continue }
                    return  // The peer is gone; the reader reports it.
                }
                offset += n
            }
        }
    }

    private static func disableSIGPIPE(_ fd: Int32) {
        #if canImport(Darwin)
        var on: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &on, socklen_t(MemoryLayout<Int32>.size))
        #endif
    }

    #if canImport(Darwin)
    private static let streamType = SOCK_STREAM
    private static let sendFlags: Int32 = 0
    #else
    private static let streamType = Int32(SOCK_STREAM.rawValue)
    private static let sendFlags = Int32(MSG_NOSIGNAL)
    #endif

    /// The descriptor, only touched on the write queue (and read once by
    /// the reader thread before it starts).
    private final class SocketState: @unchecked Sendable {
        var fd: Int32 = -1
        var shutDown = false
    }
}

// The method names `connect` and `close` hide the C functions inside the class.
private func cConnect(_ fd: Int32, _ addr: UnsafePointer<sockaddr>!, _ len: socklen_t) -> Int32 {
    connect(fd, addr, len)
}

private func cClose(_ fd: Int32) {
    _ = close(fd)
}
