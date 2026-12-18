namespace Neoplex.Core.Nvim;

/// <summary>
/// Keeps the bridges between Windows and WSL, and the distros' keep-alives,
/// matched to what Neoplex is showing (docs/design/hosts.md, When a bridge is needed).
/// </summary>
/// <remarks>
/// A bridge into a host is needed only while a server Neoplex shows runs on
/// that host and servers exist on the other one:
/// <list type="bullet">
/// <item>While a Windows server is attached, one pipe per known WSL server.</item>
/// <item>While a server in a distro is attached, one socket in that distro per known Windows server.</item>
/// </list>
/// When the last attached server on a host goes, its bridges go after
/// <see cref="Grace"/>, so a :restart or a quick switch doesn't rebuild them.
/// "Known" comes from discovery, run every <see cref="RefreshEvery"/> while
/// anything is attached, plus the attached servers themselves. Each distro is
/// kept up while a server Neoplex knows of runs in it.
/// </remarks>
public sealed class HostBridges
{
    public static HostBridges Shared { get; } = new();

    public static TimeSpan Grace { get; set; } = TimeSpan.FromSeconds(30);
    public static TimeSpan RefreshEvery { get; set; } = TimeSpan.FromSeconds(15);

    private readonly Lock _gate = new();
    /// <summary>What each owner (a window's view) is attached to.</summary>
    private readonly Dictionary<object, string> _attached = [];
    /// <summary>When each host last had an attached server, for the grace period.</summary>
    private readonly Dictionary<HostId, DateTime> _lastAttached = [];
    private List<string> _known = [];
    /// <summary>WSL servers nvim.exe asked for by name (<see cref="ReachableFrom"/>), kept like known ones.</summary>
    private readonly HashSet<string> _requested = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WslPipeBridge> _pipes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WslSocketBridge> _sockets = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _keptAlive = new(StringComparer.OrdinalIgnoreCase);
    private Timer? _timer;
    private bool _refreshing;

    /// <summary>
    /// Says what <paramref name="owner"/> is attached to now (a qualified
    /// address), or null once it is attached to nothing.
    /// </summary>
    public void Track(object owner, string? address)
    {
        if (!Hosts.WslInstalled) return;
        lock (_gate)
        {
            if (address is null) _attached.Remove(owner);
            else _attached[owner] = address;
            if (address is not null && !_known.Contains(address, StringComparer.OrdinalIgnoreCase)) _known = [.. _known, address];
            ApplyLocked();
            // Discover soon after a change, then every RefreshEvery while needed.
            _timer ??= new Timer(_ => _ = RefreshAsync(), null, TimeSpan.FromSeconds(1), RefreshEvery);
        }
    }

    /// <summary>
    /// The address a server on <paramref name="client"/> can <c>:connect</c>
    /// to for <paramref name="address"/>: the socket path itself in the same
    /// distro, or a bridge into the other host. A pipe into WSL is made on the
    /// spot; a socket into a distro only exists once that distro's bridge has
    /// it, so this asks for it and returns null until then.
    /// </summary>
    public string? ReachableFrom(HostId client, string address)
    {
        var target = NvimAddress.Parse(address);
        if (target is NvimAddress.Ssh) return null;
        var targetHost = Hosts.For(target).Id;
        if (targetHost == client) return target.Native;
        lock (_gate)
        {
            if (client.IsWindows && target is NvimAddress.Wsl)
            {
                _requested.Add(address);
                return PipeLocked(address)?.Address;
            }
            if (client.WslDistro is { } distro && target is NvimAddress.NamedPipe)
            {
                var bridge = SocketsLocked(distro);
                if (bridge.SocketFor(address) is { } socket) return socket;
                bridge.Add(address);
            }
        }
        return null;
    }

    private async Task RefreshAsync()
    {
        lock (_gate)
        {
            if (_refreshing) return;
            if (_attached.Count == 0 && _keptAlive.Count == 0 && _pipes.Count == 0 && _sockets.Count == 0)
            {
                _timer?.Dispose();
                _timer = null;
                return;
            }
            _refreshing = true;
        }
        try
        {
            var servers = await ServerDiscovery.ListAsync(null);
            lock (_gate)
            {
                _known = [.. servers.Where(s => !s.IsSsh).Select(s => s.Address).Concat(_attached.Values).Distinct(StringComparer.OrdinalIgnoreCase)];
                _requested.IntersectWith(_known);
                ApplyLocked();
            }
        }
        catch (Exception) { }
        finally
        {
            lock (_gate) _refreshing = false;
        }
    }

    /// <summary>Under the lock: adds and removes bridges and keep-alives to match what is attached and known.</summary>
    private void ApplyLocked()
    {
        var now = DateTime.UtcNow;
        foreach (var address in _attached.Values) _lastAttached[Hosts.For(address).Id] = now;
        var live = _lastAttached.Where(kv => now - kv.Value < Grace).Select(kv => kv.Key).ToHashSet();
        foreach (var gone in _lastAttached.Keys.Except(live).ToList()) _lastAttached.Remove(gone);

        var known = _known.Concat(_requested).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var wslServers = known.Where(a => NvimAddress.Parse(a) is NvimAddress.Wsl).ToList();
        var windowsPipes = known.Where(a => NvimAddress.Parse(a) is NvimAddress.NamedPipe).ToList();

        // Windows → WSL: pipes while a Windows server is attached.
        var wantPipes = live.Contains(HostId.Windows) ? wslServers : [];
        foreach (var gone in _pipes.Keys.Except(wantPipes, StringComparer.OrdinalIgnoreCase).ToList())
        {
            _pipes[gone].Dispose();
            _pipes.Remove(gone);
        }
        foreach (var address in wantPipes) PipeLocked(address);

        // WSL → Windows: a bridge in each distro with an attached server.
        var distros = live.Select(h => h.WslDistro).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in _sockets.Keys.Where(d => !distros.Contains(d)).ToList())
        {
            _sockets[gone].Dispose();
            _sockets.Remove(gone);
        }
        foreach (var distro in distros)
        {
            if (windowsPipes.Count == 0 && !_sockets.ContainsKey(distro)) continue;
            SocketsLocked(distro).Set(windowsPipes);
        }

        // Keep-alives: a distro with a server Neoplex knows of stays up.
        var busy = known.Select(a => NvimAddress.Parse(a)).OfType<NvimAddress.Wsl>().Select(w => w.Distro)
            .Concat(distros).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in _keptAlive.Except(busy).ToList())
        {
            Hosts.Wsl(gone).KeepAlive(false);
            _keptAlive.Remove(gone);
        }
        foreach (var distro in busy)
        {
            Hosts.Wsl(distro).KeepAlive(true);
            _keptAlive.Add(distro);
        }
    }

    private WslPipeBridge? PipeLocked(string address)
    {
        if (_pipes.TryGetValue(address, out var bridge)) return bridge;
        if (WslPipeBridge.Start(address) is not { } started) return null;
        return _pipes[address] = started;
    }

    private WslSocketBridge SocketsLocked(string distro)
    {
        if (!_sockets.TryGetValue(distro, out var bridge)) _sockets[distro] = bridge = new WslSocketBridge(distro);
        return bridge;
    }

    /// <summary>Takes every bridge and keep-alive down, when Neoplex quits.</summary>
    public void Shutdown()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            foreach (var p in _pipes.Values) p.Dispose();
            _pipes.Clear();
            foreach (var s in _sockets.Values) s.Dispose();
            _sockets.Clear();
            foreach (var d in _keptAlive) Hosts.Wsl(d).KeepAlive(false);
            _keptAlive.Clear();
            _attached.Clear();
        }
    }
}
