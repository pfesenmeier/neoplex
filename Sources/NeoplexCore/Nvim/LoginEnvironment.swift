import Foundation

/// Reads the environment a login shell would have.
///
/// Apps started from Finder or the Dock get a bare launchd environment, so
/// tools installed through Homebrew, mise, nix and so on aren't on PATH.
/// Running `$SHELL -l -i -c env` picks up the user's profile and rc file;
/// mise, nvm and similar tools often add to PATH only in `.zshrc`.
public enum LoginEnvironment {
    private static let marker = "__NEOPLEX_ENV_START__"

    /// Returns the login-shell environment, or `fallback` if the shell fails or
    /// takes longer than `timeout` seconds.
    public static func read(
        shell: String? = nil,
        timeout: TimeInterval = 5,
        fallback: [String: String] = ProcessInfo.processInfo.environment
    ) -> [String: String] {
        let shell = shell ?? fallback["SHELL"] ?? "/bin/zsh"
        let process = Process()
        process.executableURL = URL(fileURLWithPath: shell)
        // The marker skips anything the profile prints to stdout before env runs.
        process.arguments = ["-l", "-i", "-c", "printf '%s\\0' \(marker); /usr/bin/env -0"]
        process.environment = fallback
        process.standardInput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        let stdout = Pipe()
        process.standardOutput = stdout

        let done = DispatchSemaphore(value: 0)
        process.terminationHandler = { _ in done.signal() }
        do {
            try process.run()
        } catch {
            return fallback
        }

        // Read on another thread so a chatty profile can't fill the pipe and stall.
        let output = OutputBox()
        let readDone = DispatchSemaphore(value: 0)
        DispatchQueue.global().async {
            output.data = stdout.fileHandleForReading.readDataToEndOfFile()
            readDone.signal()
        }

        if done.wait(timeout: .now() + timeout) == .timedOut {
            // An interactive shell ignores SIGTERM, so `terminate()` would leave it running.
            kill(process.processIdentifier, SIGKILL)
            return fallback
        }
        _ = readDone.wait(timeout: .now() + 1)
        guard process.terminationStatus == 0, let env = parse(Array(output.data)), env["PATH"] != nil else {
            return fallback
        }
        return env
    }

    /// Parses `marker\0` followed by `env -0` output.
    static func parse(_ bytes: [UInt8]) -> [String: String]? {
        let fields = bytes.split(separator: 0, omittingEmptySubsequences: false).map {
            String(decoding: $0, as: UTF8.self)
        }
        guard let start = fields.firstIndex(where: { $0.hasSuffix(marker) }) else { return nil }
        var env: [String: String] = [:]
        for field in fields[(start + 1)...] {
            guard let eq = field.firstIndex(of: "=") else { continue }
            env[String(field[..<eq])] = String(field[field.index(after: eq)...])
        }
        return env
    }

    private final class OutputBox: @unchecked Sendable {
        var data = Data()
    }
}

/// Finds the nvim executable.
public enum NvimLocator {
    /// Looks for nvim on the given PATH, then in common install locations.
    public static func find(environment: [String: String]) -> URL? {
        if let explicit = environment["NEOPLEX_NVIM"], isExecutable(explicit) {
            return URL(fileURLWithPath: explicit)
        }
        let path = environment["PATH"] ?? ""
        let candidates = path.split(separator: ":").map { "\($0)/nvim" }
            + ["/opt/homebrew/bin/nvim", "/usr/local/bin/nvim", "/usr/bin/nvim"]
        return candidates.first(where: isExecutable).map { URL(fileURLWithPath: $0) }
    }

    private static func isExecutable(_ path: String) -> Bool {
        var isDir: ObjCBool = false
        return FileManager.default.fileExists(atPath: path, isDirectory: &isDir) && !isDir.boolValue
            && FileManager.default.isExecutableFile(atPath: path)
    }
}
