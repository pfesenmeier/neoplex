import Foundation

/// A server the switcher can attach to: a local nvim, or an SSH host.
public struct KnownServer: Sendable, Equatable {
    /// What `:connect` takes: a socket path, `host:port`, or `ssh://host`.
    public var address: String
    public var pid: Int32?
    /// `v:useractive`: nanoseconds since the epoch of the last key a UI
    /// sent, or 0 for none yet.
    public var active: Int64
    /// The server this window is attached to.
    public var isCurrent: Bool

    public init(address: String, pid: Int32? = nil, active: Int64 = 0, isCurrent: Bool = false) {
        self.address = address
        self.pid = pid
        self.active = active
        self.isCurrent = isCurrent
    }

    public var isSSH: Bool { address.hasPrefix("ssh://") }

    /// A short label: the socket's file name, or the SSH address.
    public var name: String {
        isSSH ? address : (address as NSString).lastPathComponent
    }
}

/// Finds the servers `:connect` would offer, for the switcher menu.
///
/// With a server attached, it asks that server (`serverlist({info = true})`
/// probes its peers, and nvim knows the SSH hosts). Without one, it scans
/// nvim's socket directory and `~/.ssh/config` itself.
public enum ServerDiscovery {
    /// Servers and SSH hosts, the same lists `:connect` with no argument shows.
    static let listLua = """
        local ok, ssh = pcall(require, 'vim.net._ssh')
        local hosts = ok and ssh.get_hosts() or {}
        return {vim.fn.serverlist({info = true}), hosts}
        """

    /// The known servers, most recently active first, then SSH hosts.
    public static func list(from client: NvimClient?, environment: [String: String]) async -> [KnownServer] {
        if let client, let result = try? await client.rpc.request("nvim_exec_lua", [.string(listLua), []]) {
            return parse(serverList: result[0] ?? [], sshHosts: result[1] ?? [])
        }
        var servers = await scan(environment: environment)
        let home = environment["HOME"] ?? NSHomeDirectory()
        let config = (try? String(contentsOfFile: home + "/.ssh/config", encoding: .utf8)) ?? ""
        servers += sshHosts(config: config).map { KnownServer(address: "ssh://" + $0) }
        return servers
    }

    /// Reads `serverlist({info = true})` and the SSH host list.
    public static func parse(serverList: MsgPackValue, sshHosts: MsgPackValue) -> [KnownServer] {
        var servers: [KnownServer] = []
        var seenPids: [Int32: Int] = [:]
        for item in serverList.arrayValue ?? [] {
            guard let address = item["addr"]?.stringValue else { continue }
            let pid = item["pid"]?.int64Value.map { Int32(truncatingIfNeeded: $0) }
            let server = KnownServer(
                address: address, pid: pid, active: item["active"]?.int64Value ?? 0,
                isCurrent: item["own"]?.boolValue ?? false)
            // A server with several addresses is listed once.
            if let pid, let index = seenPids[pid] {
                if server.isCurrent { servers[index].isCurrent = true }
                continue
            }
            if let pid { seenPids[pid] = servers.count }
            servers.append(server)
        }
        let hosts = (sshHosts.arrayValue ?? []).compactMap(\.stringValue)
        return sorted(servers) + hosts.map { KnownServer(address: "ssh://" + $0) }
    }

    /// The current server first, then by last activity.
    static func sorted(_ servers: [KnownServer]) -> [KnownServer] {
        servers.enumerated().sorted { a, b in
            if a.element.isCurrent != b.element.isCurrent { return a.element.isCurrent }
            if a.element.active != b.element.active { return a.element.active > b.element.active }
            return a.offset < b.offset
        }.map(\.element)
    }

    /// Host names from an ssh config: `Host` patterns without wildcards or negation.
    public static func sshHosts(config: String) -> [String] {
        var hosts: [String] = []
        for line in config.split(whereSeparator: \.isNewline) {
            let words = line.split(whereSeparator: { $0 == " " || $0 == "\t" || $0 == "=" })
            guard let keyword = words.first, keyword.lowercased() == "host" else { continue }
            for pattern in words.dropFirst() {
                if pattern.hasPrefix("#") { break }
                if pattern.contains(where: { "*?!".contains($0) }) { continue }
                let host = String(pattern)
                if !hosts.contains(host) { hosts.append(host) }
            }
        }
        return hosts
    }

    /// nvim's run directories: `${XDG_RUNTIME_DIR:-$TMPDIR}/nvim.$USER`.
    public static func socketRoot(environment: [String: String]) -> String {
        let base = environment["XDG_RUNTIME_DIR"].flatMap { $0.isEmpty ? nil : $0 }
            ?? environment["TMPDIR"].flatMap { $0.isEmpty ? nil : $0 } ?? "/tmp"
        let user = environment["USER"] ?? NSUserName()
        return (base as NSString).appendingPathComponent("nvim.\(user)")
    }

    /// Socket files under the run directories whose name starts with "nvim".
    public static func socketCandidates(environment: [String: String]) -> [String] {
        let root = socketRoot(environment: environment)
        let fm = FileManager.default
        var paths: [String] = []
        for dir in (try? fm.contentsOfDirectory(atPath: root)) ?? [] {
            let dirPath = (root as NSString).appendingPathComponent(dir)
            for name in (try? fm.contentsOfDirectory(atPath: dirPath)) ?? [] where name.hasPrefix("nvim") {
                let path = (dirPath as NSString).appendingPathComponent(name)
                if (try? fm.attributesOfItem(atPath: path)[.type] as? FileAttributeType) == .typeSocket {
                    paths.append(path)
                }
            }
        }
        return paths.sorted()
    }

    /// Probes every candidate socket at once and keeps the ones that answer.
    /// A socket that refuses or doesn't answer in time is left alone: it may
    /// belong to a server that is still starting.
    public static func scan(environment: [String: String], timeout: Duration = .seconds(1)) async -> [KnownServer] {
        let candidates = socketCandidates(environment: environment)
        let found = await withTaskGroup(of: KnownServer?.self) { group in
            for path in candidates { group.addTask { await probe(path, timeout: timeout) } }
            var found: [KnownServer] = []
            for await server in group { if let server { found.append(server) } }
            return found
        }
        return sorted(found.sorted { $0.address < $1.address })
    }

    /// Asks one server for its pid and `v:useractive`.
    public static func probe(_ address: String, timeout: Duration) async -> KnownServer? {
        let socket = NvimSocket(address: address) {}
        guard (try? await socket.connect()) != nil else { return nil }
        defer { socket.close() }
        // Closing the socket fails the request, so a busy server can't hang the probe.
        let timer = Task {
            try await Task.sleep(for: timeout)
            socket.close()
        }
        defer { timer.cancel() }
        guard let answer = try? await socket.rpc.request("nvim_eval", ["[getpid(), v:useractive]"]),
              let pid = answer[0]?.int64Value
        else { return nil }
        return KnownServer(address: address, pid: Int32(truncatingIfNeeded: pid), active: answer[1]?.int64Value ?? 0)
    }
}
