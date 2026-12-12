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
        // The marker skips anything the profile prints to stdout before env runs.
        let arguments = [shell, "-l", "-i", "-c", "printf '%s\\0' \(marker); /usr/bin/env -0"]
        let environment = fallback.map { "\($0.key)=\($0.value)" }

        var fds: [Int32] = [-1, -1]
        guard pipe(&fds) == 0 else { return fallback }
        let (readFD, writeFD) = (fds[0], fds[1])
        let pid: pid_t
        do {
            pid = try spawnDetached(arguments, environment: environment, stdout: writeFD)
        } catch {
            close(readFD)
            close(writeFD)
            return fallback
        }
        close(writeFD)

        let status = StatusBox()
        let done = DispatchSemaphore(value: 0)
        DispatchQueue.global().async {
            var raw: Int32 = 0
            while waitpid(pid, &raw, 0) == -1 && errno == EINTR {}
            status.value = raw
            done.signal()
        }

        // Read on another thread so a chatty profile can't fill the pipe and stall.
        let output = OutputBox()
        let readDone = DispatchSemaphore(value: 0)
        DispatchQueue.global().async {
            output.data = FileHandle(fileDescriptor: readFD, closeOnDealloc: true).readDataToEndOfFile()
            readDone.signal()
        }

        if done.wait(timeout: .now() + timeout) == .timedOut {
            // An interactive shell ignores SIGTERM, so SIGTERM would leave it running.
            // The shell leads its own process group, so this also stops anything it started.
            kill(-pid, SIGKILL)
            kill(pid, SIGKILL)
            return fallback
        }
        _ = readDone.wait(timeout: .now() + 1)
        // A raw wait status of 0 means the shell exited normally with status 0.
        guard status.value == 0, let env = parse(Array(output.data)), env["PATH"] != nil else {
            return fallback
        }
        return env
    }

    /// Starts the shell in a new session, with no controlling terminal.
    ///
    /// When the app is launched from a terminal, an interactive shell that
    /// shares that terminal tries to take it over, gets stopped by job control
    /// (SIGTTOU/SIGTTIN) and only goes away at the timeout. A new session has
    /// no terminal to fight over.
    private static func spawnDetached(_ arguments: [String], environment: [String], stdout: Int32) throws -> pid_t {
        #if canImport(Darwin)
        var actions: posix_spawn_file_actions_t?
        var attributes: posix_spawnattr_t?
        #else
        var actions = posix_spawn_file_actions_t()
        var attributes = posix_spawnattr_t()
        #endif
        posix_spawn_file_actions_init(&actions)
        defer { posix_spawn_file_actions_destroy(&actions) }
        posix_spawn_file_actions_addopen(&actions, 0, "/dev/null", O_RDONLY, 0)
        posix_spawn_file_actions_adddup2(&actions, stdout, 1)
        posix_spawn_file_actions_addopen(&actions, 2, "/dev/null", O_WRONLY, 0)

        posix_spawnattr_init(&attributes)
        defer { posix_spawnattr_destroy(&attributes) }
        // Default signal handling and an empty mask, as a fresh process would have.
        var defaults = sigset_t()
        sigfillset(&defaults)
        posix_spawnattr_setsigdefault(&attributes, &defaults)
        var empty = sigset_t()
        sigemptyset(&empty)
        posix_spawnattr_setsigmask(&attributes, &empty)
        // SETSID gives the shell its own session. CLOEXEC_DEFAULT keeps the app's
        // other descriptors (the nvim pipes) out of the shell.
        #if canImport(Darwin)
        let flags = POSIX_SPAWN_SETSID | POSIX_SPAWN_CLOEXEC_DEFAULT
        #else
        // glibc has no CLOEXEC_DEFAULT, and Swift doesn't import its SETSID (0x80).
        // Only the Mac app reads the login environment; this keeps the core building on Linux.
        let flags: Int32 = 0x80
        #endif
        posix_spawnattr_setflags(&attributes, Int16(flags | POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK))

        let argv = arguments.map { strdup($0) } + [nil]
        let envp = environment.map { strdup($0) } + [nil]
        defer {
            argv.forEach { free($0) }
            envp.forEach { free($0) }
        }
        var pid: pid_t = 0
        let result = posix_spawn(&pid, arguments[0], &actions, &attributes, argv, envp)
        guard result == 0 else { throw POSIXError(POSIXErrorCode(rawValue: result) ?? .EIO) }
        return pid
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

    private final class StatusBox: @unchecked Sendable {
        var value: Int32 = -1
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
