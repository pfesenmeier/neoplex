using System.Text;
using Neoplex.Core.MsgPack;
using Neoplex.Core.Redraw;
using Neoplex.Core.Replay;

namespace Neoplex.Core.Nvim;

/// <summary>
/// A window's tie to nvim, which outlives any one connection. A port of the
/// Mac app's NvimSession (roadmap M4b).
/// </summary>
/// <remarks>
/// Starts with one <see cref="NvimClient"/> and replaces it when nvim asks:
/// on <c>restart</c> it waits for the old channel to close and attaches to
/// the new server; on <c>connect</c> it attaches to the other server at once.
/// A closed channel only ends the session when neither came first.
///
/// Each client raises its events on its own reader thread. Every event is
/// handled under one lock and tagged with the client's generation, so events
/// from consecutive connections stay in order and a replaced client is
/// ignored. The handler runs under that lock: apply redraws to the model
/// there, and post anything else to the UI thread.
/// </remarks>
public sealed class NvimSession : IDisposable
{
    public abstract record Event
    {
        /// <summary>A redraw batch. Fresh marks the first batch of a new connection: start from an empty model.</summary>
        public sealed record Redraw(List<RedrawEvent> Batch, bool Fresh) : Event;
        public sealed record Notification(string Method, IReadOnlyList<MsgPackValue> Params) : Event;
        public sealed record Stderr(string Line) : Event;
        /// <summary>The attached server's cwd or repo changed.</summary>
        public sealed record IdentityChanged(ServerIdentity Identity) : Event;
        /// <summary>nvim asked this UI to move; the attach is under way.</summary>
        public sealed record Moving(Move Move) : Event;
        /// <summary>A move finished and the UI is attached to the new server.</summary>
        public sealed record Attached(string? Address, NvimVersion Version) : Event;
        /// <summary>A move failed. Nothing is attached until <see cref="Connect"/> is called.</summary>
        /// <param name="Previous">The server attached before, when it is still running, to go back to.</param>
        public sealed record AttachFailed(string Address, string Message, string? Previous) : Event
        {
            public override string ToString() => $"Could not attach to {Address}: {Message}";
        }
        /// <summary>The connection closed with no move pending. Nothing is attached.</summary>
        public sealed record Ended(Disconnect Disconnect) : Event;
    }

    public abstract record Move(string Address)
    {
        public sealed record Restart(string Address) : Move(Address);
        public sealed record Connect(string Address) : Move(Address);
    }

    /// <summary>How long a restarted server gets to start listening.</summary>
    public static TimeSpan RestartRetry { get; set; } = TimeSpan.FromSeconds(10);
    public static TimeSpan ConnectRetry { get; set; } = TimeSpan.FromSeconds(2);

    private readonly NvimClient.Options _template;
    private readonly Action<Event> _handler;
    private readonly RecordingWriter? _recorder;
    private readonly Lock _gate = new();

    // Under _gate.
    private NvimClient? _current;
    private (int Columns, int Rows) _size;
    private Func<string, IReadOnlyList<MsgPackValue>, MsgPackValue>? _requestHandler;
    private bool? _focused;
    /// <summary>Addresses of servers this session started (directly or by :restart). Closing the window quits those and detaches from others.</summary>
    private readonly HashSet<string> _owned = new(StringComparer.OrdinalIgnoreCase);
    private int _generation;
    private bool _attaching;
    private Disconnect? _closedWhileAttaching;
    private (string Address, MsgPackValue Config, string? Container)? _pendingRestart;
    private bool _freshNext;
    /// <summary>The server before the last connect or detach, to offer going back to.</summary>
    private (string Address, NvimClient.ServerInfo? Info)? _previous;
    private readonly List<NvimClient> _retired = [];

    /// <param name="options">The first connection (spawned, or Server for --server); later connections copy everything but the address.</param>
    /// <param name="handler">Receives every event, in order, under the session's lock.</param>
    public NvimSession(NvimClient.Options options, Action<Event> handler)
    {
        _template = options;
        _handler = handler;
        _size = (options.Columns, options.Rows);
        _recorder = options.Recorder ?? (options.RecordPath is { } path ? new RecordingWriter(path) : null);
    }

    /// <summary>The client of the current connection, null while moving or after the end.</summary>
    public NvimClient? Current { get { lock (_gate) return _current; } }

    /// <summary>Whether the current server is one this session started, so closing the window should quit it rather than detach.</summary>
    public bool OwnsServer
    {
        get
        {
            lock (_gate)
            {
                if (_current is not { } client) return false;
                return client.IsChild || (client.Address is { } a && _owned.Contains(a));
            }
        }
    }

    /// <summary>Answers requests from every connection's server (the clipboard provider's).</summary>
    public Func<string, IReadOnlyList<MsgPackValue>, MsgPackValue>? RequestHandler
    {
        set
        {
            NvimClient? client;
            lock (_gate)
            {
                _requestHandler = value;
                client = _current;
            }
            if (client?.Version is not null) client.Rpc.RequestHandler = value;
        }
    }

    /// <summary>Remembers the grid size for the next attach and asks the current server for it.</summary>
    public void TryResize(int columns, int rows)
    {
        NvimClient? client;
        lock (_gate)
        {
            _size = (columns, rows);
            client = _attaching ? null : _current;
        }
        client?.TryResize(columns, rows);
    }

    /// <summary>Tells the current server, and each one attached later, whether the window has focus.</summary>
    public void SetFocus(bool focused)
    {
        NvimClient? client;
        lock (_gate)
        {
            _focused = focused;
            client = _attaching ? null : _current;
        }
        client?.SetFocus(focused);
    }

    /// <summary>Attaches the first connection. Throws what <see cref="NvimClient.StartAsync"/> throws.</summary>
    public async Task<NvimVersion> StartAsync()
    {
        NvimClient client;
        lock (_gate) client = MakeClient(_template.Server, [], TimeSpan.Zero, _template.Container);
        try
        {
            var version = await client.StartAsync();
            lock (_gate)
            {
                if (_template.Server is null && client.Address is { } a) _owned.Add(a);
                FinishAttach(client);
            }
            return version;
        }
        catch
        {
            lock (_gate) Abandon();
            throw;
        }
    }

    /// <summary>
    /// Moves to another server. With a server attached this runs
    /// <c>:connect &lt;address&gt;</c> there, so nvim's own rules about
    /// stopping or keeping the old server apply. Without one it attaches directly.
    /// </summary>
    public void Connect(string address)
    {
        NvimClient? client;
        lock (_gate)
        {
            client = _attaching ? null : _current;
            if (client is null && !_attaching)
            {
                Attach(address, new Move.Connect(address), [("addr", address)], ConnectRetry);
                return;
            }
        }
        // nvim in a container knows its sockets by their path there. Across
        // hosts nvim can't reach a wslc:// address itself.
        if (client?.Container is { } from
            && NvimAddress.Parse(address) is NvimAddress.Wslc to && from.Equals(to.Container, StringComparison.OrdinalIgnoreCase))
            address = to.Path;
        client?.CommandAsCurrentUi("connect " + EscapeCommandArgument(address));
    }

    /// <summary>Counts the server at this address as one this session started, so closing quits it rather than detaches.</summary>
    public void Own(string address)
    {
        lock (_gate) _owned.Add(address);
    }

    /// <summary>Detaches this UI and leaves the server running. Ended(Detached) follows once the server has closed the channel.</summary>
    public void Detach() => Current?.CommandAsCurrentUi("detach");

    /// <summary>Ends the current connection without asking nvim (see <see cref="NvimClient.Terminate"/>).</summary>
    public void Terminate() => Current?.Terminate();

    /// <summary>Escapes an address for an Ex command line.</summary>
    public static string EscapeCommandArgument(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c is ' ' or '\\' or '|' or '"' or '%' or '#') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    // MARK: Under the lock

    /// <param name="container">The container the server runs in, when its address doesn't say (a TCP port it publishes).</param>
    private NvimClient MakeClient(string? server, IReadOnlyList<(string, MsgPackValue)> chanConfig, TimeSpan retry, string? container)
    {
        int gen = ++_generation;
        var options = _template with
        {
            Server = server,
            ChanConfig = chanConfig,
            ConnectRetry = retry,
            Recorder = _recorder,
            RecordPath = null,
            Columns = _size.Columns,
            Rows = _size.Rows,
            // Files only apply to a spawned nvim.
            Files = server is null ? _template.Files : [],
            Container = container,
        };
        var client = new NvimClient(options) { RequestHandler = _requestHandler };
        client.Redraw += batch => Route(gen, () =>
        {
            _handler(new Event.Redraw(batch, _freshNext));
            _freshNext = false;
        });
        client.OtherNotification += (method, args) => Route(gen, () => _handler(new Event.Notification(method, args)));
        client.Stderr += line => Route(gen, () => _handler(new Event.Stderr(line)));
        client.IdentityChanged += identity => Route(gen, () => _handler(new Event.IdentityChanged(identity)));
        // A server in a container names addresses as the container sees them; make them reachable from Windows.
        client.Restart += (reported, config) => Route(gen, () =>
        {
            var address = client.Qualify(reported);
            _pendingRestart = (address, config, ContainerOf(client, address));
            _handler(new Event.Moving(new Move.Restart(address)));
        });
        client.Connect += reported => Route(gen, () =>
        {
            var address = client.Qualify(reported);
            if (_current?.Address is { } name) _previous = (name, _current.Info);
            _handler(new Event.Moving(new Move.Connect(address)));
            // nvim has already detached this UI from the old server.
            Retire(_current);
            Attach(address, new Move.Connect(address), [("addr", reported)], ConnectRetry, ContainerOf(client, address));
        });
        client.Closed += disconnect => Route(gen, () => OnClosed(disconnect));
        _attaching = true;
        _closedWhileAttaching = null;
        _pendingRestart = null;
        _current = client;
        return client;
    }

    private void Route(int gen, Action action)
    {
        lock (_gate)
        {
            // A client that was replaced has nothing more to say.
            if (gen != _generation) return;
            action();
        }
    }

    private void OnClosed(Disconnect disconnect)
    {
        if (_pendingRestart is { } restart)
        {
            // The old server has exited; the new one is starting.
            var config = restart.Config.MapValue?
                .Where(kv => kv.Key.StringValue is not null)
                .Select(kv => (kv.Key.StringValue!, kv.Value))
                .ToList() ?? [];
            Retire(_current);
            Attach(restart.Address, new Move.Restart(restart.Address), config, RestartRetry, restart.Container);
        }
        else if (_attaching)
        {
            // StartAsync reports it, or FinishAttach once it returns.
            _closedWhileAttaching = disconnect;
        }
        else
        {
            End(disconnect);
        }
    }

    private void FinishAttach(NvimClient client)
    {
        _attaching = false;
        if (_focused is bool focused) client.SetFocus(focused);
        // The window may have changed size while attaching.
        if (_size != (client.Settings.Columns, client.Settings.Rows)) client.TryResize(_size.Columns, _size.Rows);
        if (_closedWhileAttaching is { } disconnect)
        {
            _closedWhileAttaching = null;
            End(disconnect);
        }
    }

    /// <summary>A start failed: nothing is attached, and that client's later events are ignored.</summary>
    private void Abandon()
    {
        _attaching = false;
        Retire(_current);
        _current = null;
        _generation++;
    }

    /// <summary>
    /// The container a server named by <paramref name="from"/> runs in: a
    /// loopback port seen from inside a container is that container's own
    /// (Neoplex only uses ports published under the same number).
    /// </summary>
    private static string? ContainerOf(NvimClient from, string address) =>
        from.Container is { } c && NvimAddress.Parse(address) is NvimAddress.Tcp { Host: "127.0.0.1" or "localhost" or "::1" } ? c : null;

    private void Attach(string address, Move move, IReadOnlyList<(string, MsgPackValue)> chanConfig, TimeSpan retry, string? container = null)
    {
        var client = MakeClient(address, chanConfig, retry, container);
        int gen = _generation;
        _freshNext = true;
        _ = Task.Run(async () =>
        {
            try
            {
                var version = await client.StartAsync();
                Route(gen, () =>
                {
                    if (move is Move.Restart && client.Address is { } name) _owned.Add(name);
                    _handler(new Event.Attached(client.Address, version));
                    FinishAttach(client);
                });
            }
            catch (Exception e) when (e is NvimClient.StartException or IOException)
            {
                Route(gen, () =>
                {
                    Abandon();
                    _handler(new Event.AttachFailed(address, e.Message, PreviousIfRunning()));
                });
            }
        });
    }

    private void End(Disconnect disconnect)
    {
        var old = _current;
        _current = null;
        // After a detach the server is still there to go back to.
        if (old?.Address is { } name) _previous = (name, old.Info);
        Retire(old);
        _handler(new Event.Ended(disconnect));
    }

    /// <summary>A client whose connection is over, kept to dispose with the session.</summary>
    private void Retire(NvimClient? client)
    {
        if (client is not null && !_retired.Contains(client)) _retired.Add(client);
    }

    /// <summary>The previous server's address, if it is still running here.</summary>
    private string? PreviousIfRunning()
    {
        if (_previous is not { } previous) return null;
        if (previous.Info is { IsLocal: true } info) return NvimClient.IsAlive(info.Pid) ? previous.Address : null;
        return previous.Address;
    }

    public void Dispose()
    {
        List<NvimClient> retired;
        NvimClient? current;
        lock (_gate)
        {
            _generation++;
            retired = [.. _retired];
            current = _current;
            _current = null;
        }
        current?.Dispose();
        foreach (var c in retired) c.Release();
        if (_template.Recorder is null) _recorder?.Dispose();
    }
}
