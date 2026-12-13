using Neoplex.Core.MsgPack;
using Neoplex.Core.Rpc;

namespace Neoplex.Core.Nvim;

/// <summary>A server the switcher can attach to: a local nvim, or an SSH host.</summary>
/// <param name="Address">What :connect takes: a pipe, host:port, or ssh://host.</param>
/// <param name="Active"><c>v:useractive</c>: nanoseconds since the epoch of the last key a UI sent, or 0 for none yet.</param>
/// <param name="IsCurrent">The server this window is attached to.</param>
/// <param name="Identity">Its cwd and repo, when a probe got an answer.</param>
public sealed record KnownServer(string Address, int? Pid = null, long Active = 0, bool IsCurrent = false, ServerIdentity? Identity = null)
{
    public bool IsSsh => Address.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase);

    /// <summary>Where it runs: a container's name, or null for this machine.</summary>
    public string? Host => NvimAddress.Parse(Address) is NvimAddress.Wslc w ? w.Container : null;

    /// <summary>A short label: the pipe's name, or the SSH address.</summary>
    public string Name => IsSsh ? Address : NvimAddress.Parse(Address).Name;
}

/// <summary>
/// Finds the servers :connect would offer, for the switcher (open question 15).
/// With a server attached, it asks that server (<c>serverlist({info = true})</c>
/// probes its peers, and nvim knows the SSH hosts). Without one, it lists
/// <c>\\.\pipe\</c> for nvim's pipes, probes each, and reads ~/.ssh/config.
/// </summary>
public static class ServerDiscovery
{
    /// <summary>The known servers, the current one first, then most recently active, then SSH hosts.</summary>
    public static async Task<List<KnownServer>> ListAsync(NvimClient? client)
    {
        if (client is not null)
        {
            try
            {
                var request = client.Rpc.RequestAsync("nvim_exec_lua", LuaScripts.ServerList, MsgPackValue.EmptyArray)
                    .WaitAsync(TimeSpan.FromSeconds(2));
                // nvim.exe's serverlist only lists itself, so a local server's peers come from the pipe scan.
                var scan = client.Info is { IsLocal: true } ? ScanAsync() : Task.FromResult(new List<KnownServer>());
                var result = await request;
                var listed = Parse(result[0] ?? MsgPackValue.EmptyArray, result[1] ?? MsgPackValue.EmptyArray);
                // serverlist has no cwd, so the servers it names are probed too.
                var probed = WithIdentities(listed);
                return Merge(await probed, await scan);
            }
            catch (Exception e) when (e is RpcException or TimeoutException or InvalidOperationException) { }
        }
        var servers = await ScanAsync();
        var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
        string text = "";
        try { text = File.ReadAllText(config); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        servers.AddRange(SshHosts(text).Select(h => new KnownServer("ssh://" + h)));
        return servers;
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

    /// <summary>Adds scanned servers that nvim didn't list (by pid or address), keeping SSH hosts last.</summary>
    public static List<KnownServer> Merge(List<KnownServer> listed, IEnumerable<KnownServer> scanned)
    {
        var servers = listed.Where(s => !s.IsSsh).ToList();
        var pids = servers.Select(s => s.Pid).OfType<int>().ToHashSet();
        var addresses = servers.Select(s => s.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        servers.AddRange(scanned.Where(s => !(s.Pid is int p && pids.Contains(p)) && !addresses.Contains(s.Address)));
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

    /// <summary>nvim.exe's default addresses: pipes named nvim.&lt;pid&gt;.&lt;n&gt;, written as nvim prints them.</summary>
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
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException or InvalidOperationException)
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
