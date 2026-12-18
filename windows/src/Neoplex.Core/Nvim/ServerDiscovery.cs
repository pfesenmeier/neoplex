using Neoplex.Core.MsgPack;
using Neoplex.Core.Rpc;

namespace Neoplex.Core.Nvim;

/// <summary>A server the switcher can attach to: nvim on Windows or in a WSL distro, or an SSH host.</summary>
/// <param name="Address">Written for any host: a pipe, host:port, wsl://distro/path, or ssh://host.</param>
/// <param name="Active"><c>v:useractive</c>: nanoseconds since the epoch of the last key a UI sent, or 0 for none yet.</param>
/// <param name="IsCurrent">The server this window is attached to.</param>
/// <param name="Identity">Its cwd and repo, when a probe got an answer.</param>
public sealed record KnownServer(string Address, int? Pid = null, long Active = 0, bool IsCurrent = false, ServerIdentity? Identity = null)
{
    public bool IsSsh => Address.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase);

    /// <summary>Where it runs: Windows or a distro. Null for an SSH host.</summary>
    public HostId? Host => IsSsh ? null : Hosts.For(Address).Id;

    /// <summary>A short label: the pipe's or socket's name, or the SSH address.</summary>
    public string Name => IsSsh ? Address : NvimAddress.Parse(Address).Name;
}

/// <summary>
/// Finds the servers :connect would offer, on every host, for the switcher
/// (docs/design/hosts.md). Windows' pipes are scanned and probed; each running
/// WSL distro lists its own sockets (a stopped distro isn't started for it);
/// SSH hosts come from ~/.ssh/config. With a server attached, that server's
/// own <c>serverlist({info = true})</c> is asked too.
/// </summary>
public static class ServerDiscovery
{
    /// <summary>
    /// The known servers on every host, the current one first, then most
    /// recently active, then SSH hosts. <paramref name="client"/> is the
    /// server this window shows, if any.
    /// </summary>
    public static async Task<List<KnownServer>> ListAsync(NvimClient? client, CancellationToken cancel = default)
    {
        var windows = ScanAsync();
        var distros = DistroServersAsync(cancel);
        List<KnownServer> listed = [];
        if (client is not null)
        {
            try
            {
                var result = await client.Rpc.RequestAsync("nvim_exec_lua", LuaScripts.ServerList, MsgPackValue.EmptyArray)
                    .WaitAsync(TimeSpan.FromSeconds(2), cancel);
                listed = [.. Parse(result[0] ?? MsgPackValue.EmptyArray, result[1] ?? MsgPackValue.EmptyArray)
                    .Select(s => s.IsSsh ? s : s with { Address = client.Qualify(s.Address) })];
            }
            catch (Exception e) when (e is RpcException or TimeoutException or InvalidOperationException) { }
        }
        // The hosts' own lists carry identities. The attached server adds which
        // one is current, its SSH hosts, and servers no scan reaches.
        var host = client?.Host.Id;
        var pid = client?.Info?.Pid;
        var current = listed.Where(s => s.IsCurrent).Select(s => s.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var scanned = (await windows).Concat(await distros)
            .Select(s => current.Contains(s.Address) || s.Pid == pid && pid is not null && s.Host == host ? s with { IsCurrent = true } : s)
            .ToList();
        var extras = await WithIdentities([.. listed.Where(s => !s.IsSsh
            && !scanned.Any(x => x.Address.Equals(s.Address, StringComparison.OrdinalIgnoreCase) || x.Pid == s.Pid && s.Pid is not null && x.Host == s.Host))]);
        var found = Merge([.. scanned, .. listed.Where(s => s.IsSsh)], extras);
        if (found.Any(s => s.IsSsh)) return found;
        var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
        string text = "";
        try { text = File.ReadAllText(config); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return [.. found, .. SshHosts(text).Select(h => new KnownServer("ssh://" + h))];
    }

    /// <summary>The servers in every running distro, asked at once. A distro that fails to answer adds none.</summary>
    public static async Task<List<KnownServer>> DistroServersAsync(CancellationToken cancel = default)
    {
        if (!Hosts.WslInstalled) return [];
        var running = await Hosts.DistrosAsync(running: true, cancel);
        var lists = await Task.WhenAll(running.Select(d => d.DiscoverAsync(cancel)));
        return [.. lists.SelectMany(l => l)];
    }

    /// <summary>Reads <c>serverlist({info = true})</c> and the SSH host list.</summary>
    public static List<KnownServer> Parse(MsgPackValue serverList, MsgPackValue sshHosts)
    {
        var servers = new List<KnownServer>();
        var seenPids = new Dictionary<int, int>();
        foreach (var item in serverList.ArrayValue ?? [])
        {
            if (item["addr"]?.StringValue is not string address) continue;
            int? pid = item["pid"]?.IntValue;
            var server = new KnownServer(address, pid, item["active"]?.Int64Value ?? 0, item["own"]?.BoolValue ?? false);
            // A server with several addresses is listed once.
            if (pid is int p && seenPids.TryGetValue(p, out int index))
            {
                if (server.IsCurrent) servers[index] = servers[index] with { IsCurrent = true };
                continue;
            }
            if (pid is int q) seenPids[q] = servers.Count;
            servers.Add(server);
        }
        var hosts = (sshHosts.ArrayValue ?? []).Select(h => h.StringValue).OfType<string>();
        return [.. Sorted(servers), .. hosts.Select(h => new KnownServer("ssh://" + h))];
    }

    /// <summary>
    /// Adds scanned servers that nvim didn't list, keeping SSH hosts last. A
    /// server is the same when its address is, or its pid on the same host is
    /// (a Linux pid and a Windows pid can be equal).
    /// </summary>
    public static List<KnownServer> Merge(List<KnownServer> listed, IEnumerable<KnownServer> scanned)
    {
        var servers = listed.Where(s => !s.IsSsh).ToList();
        var pids = servers.Where(s => s.Pid is not null).Select(s => (s.Host, s.Pid)).ToHashSet();
        var addresses = servers.Select(s => s.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var s in scanned)
        {
            if (s.Pid is not null && pids.Contains((s.Host, s.Pid)) || addresses.Contains(s.Address)) continue;
            servers.Add(s);
            addresses.Add(s.Address);
            if (s.Pid is not null) pids.Add((s.Host, s.Pid));
        }
        return [.. Sorted(servers), .. listed.Where(s => s.IsSsh)];
    }

    /// <summary>The current server first, then by last activity, keeping the given order for ties.</summary>
    public static List<KnownServer> Sorted(IEnumerable<KnownServer> servers) =>
        servers.Select((s, i) => (s, i))
            .OrderByDescending(x => x.s.IsCurrent)
            .ThenByDescending(x => x.s.Active)
            .ThenBy(x => x.i)
            .Select(x => x.s)
            .ToList();

    /// <summary>Host names from an ssh config: Host patterns without wildcards or negation.</summary>
    public static List<string> SshHosts(string config)
    {
        var hosts = new List<string>();
        foreach (var line in config.Split('\n'))
        {
            var words = line.Split([' ', '\t', '=', '\r'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0 || !words[0].Equals("host", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var pattern in words.Skip(1))
            {
                if (pattern.StartsWith('#')) break;
                if (pattern.IndexOfAny(['*', '?', '!']) >= 0) continue;
                if (!hosts.Contains(pattern)) hosts.Add(pattern);
            }
        }
        return hosts;
    }

    /// <summary>
    /// nvim.exe's default addresses: pipes named nvim.&lt;pid&gt;.&lt;n&gt;,
    /// written as nvim prints them. Neoplex's bridge pipes (<c>neoplex.wsl.…</c>)
    /// don't match: they are WSL servers, listed by their distro.
    /// </summary>
    public static List<string> PipeCandidates()
    {
        if (!OperatingSystem.IsWindows()) return [];
        try
        {
            return Directory.GetFiles(@"\\.\pipe\")
                .Select(Path.GetFileName)
                .OfType<string>()
                .Where(n => n.StartsWith("nvim", StringComparison.OrdinalIgnoreCase))
                .Select(n => "//./pipe/" + n)
                .Order(StringComparer.Ordinal)
                .ToList();
        }
        catch (IOException) { return []; }
    }

    /// <summary>
    /// Probes every candidate pipe at once and keeps the ones that answer. A
    /// pipe that doesn't answer in time is left alone: it may belong to a
    /// server that is still starting.
    /// </summary>
    public static async Task<List<KnownServer>> ScanAsync(TimeSpan? timeout = null)
    {
        var probes = PipeCandidates().Select(a => ProbeAsync(a, timeout ?? TimeSpan.FromSeconds(1)));
        var found = (await Task.WhenAll(probes)).OfType<KnownServer>();
        return Sorted(found);
    }

    /// <summary>Probes each server that has no identity yet; one that doesn't answer stays as it was.</summary>
    public static async Task<List<KnownServer>> WithIdentities(List<KnownServer> servers, TimeSpan? timeout = null)
    {
        var probes = servers.Select(async s =>
        {
            if (s.IsSsh || s.Identity is not null) return s;
            try
            {
                var probed = await ProbeAsync(s.Address, timeout ?? TimeSpan.FromSeconds(1));
                return probed?.Identity is { } identity ? s with { Identity = identity } : s;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException or InvalidOperationException or HostException)
            {
                return s;
            }
        });
        return [.. await Task.WhenAll(probes)];
    }

    /// <summary>Asks one server for its pid, <c>v:useractive</c> and identity (Lua/identity.lua).</summary>
    public static async Task<KnownServer?> ProbeAsync(string address, TimeSpan timeout)
    {
        Stream stream;
        try
        {
            stream = await NvimTransport.ConnectAsync(NvimAddress.Parse(address), TimeSpan.Zero);
        }
        catch (NvimTransport.ConnectException) { return null; }
        using var rpc = new RpcConnection(stream, stream);
        rpc.Start();
        try
        {
            // Disposing the connection fails the request, so a busy server can't hang the probe.
            var answer = await rpc.RequestAsync("nvim_exec_lua", LuaScripts.Identity, MsgPackValue.EmptyArray).WaitAsync(timeout);
            if (answer["pid"]?.IntValue is not int pid) return null;
            return new KnownServer(address, pid, answer["active"]?.Int64Value ?? 0, Identity: ServerIdentity.Parse(answer));
        }
        catch (Exception e) when (e is RpcException or TimeoutException) { return null; }
    }
}
