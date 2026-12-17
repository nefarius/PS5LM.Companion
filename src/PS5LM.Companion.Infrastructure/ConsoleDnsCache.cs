using System.Net;
using System.Net.Sockets;
using System.Threading;

using PS5LM.Companion.Core.Discovery;

namespace PS5LM.Companion.Infrastructure;

/// <summary>
/// Reuses console host lookups for <see cref="Lifetime"/>. Each name is asked as IPv4 first; IPv6 is queried only when
/// that name has no IPv4 address. IP literals never reach DNS. A failed lookup is not remembered.
/// </summary>
public sealed class ConsoleDnsCache : IDisposable
{
    /// <summary>Five minutes. Long enough that status polling does not talk to DNS, short enough that a renamed host recovers.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _clock;
    private readonly Func<string, AddressFamily, CancellationToken, Task<IPAddress[]>> _lookup;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _hostGeneration = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _generations = new();
    private int _handlerGeneration;
    private int _floor;
    private readonly AsyncLocal<HostPin?> _held = new();

    public ConsoleDnsCache(TimeProvider clock, TimeSpan lifetime, Func<string, AddressFamily, CancellationToken, Task<IPAddress[]>>? lookup = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        Lifetime = lifetime;
        _lookup = lookup ?? SystemLookup;
    }

    public TimeSpan Lifetime { get; }

    internal ConsoleDnsCache Isolated(TimeSpan lifetime) => new(_clock, lifetime, _lookup);

    /// <summary>Bumps when sockets are retired. One console's edit does not change another console's generation.</summary>
    internal int HandlerGeneration => Volatile.Read(ref _handlerGeneration);

    /// <summary>The socket generation for one host. A host that was not retired stays on the original pool.</summary>
    internal int GenerationFor(string host)
    {
        lock (_generations)
        {
            return !string.IsNullOrWhiteSpace(host) && _hostGeneration.TryGetValue(host, out var generation)
                ? generation
                : _floor;
        }
    }

    /// <summary>Runs after a caller has an entry and before it takes that entry's gate. Tests use it to sweep in that gap.</summary>
    internal Action? BeforeWaiting { get; set; }

    /// <summary>Names still held. A failed, canceled, expired, or invalidated lookup does not count.</summary>
    internal int RetainedHosts
    {
        get
        {
            lock (_entries)
            {
                return _entries.Count;
            }
        }
    }

    public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        token.ThrowIfCancellationRequested();
        if (IPAddress.TryParse(host, out var literal))
        {
            return [literal];
        }

        var entry = EntryFor(host);
        try
        {
            if (Fresh(entry) is { } cached)
            {
                return cached;
            }

            // Another lookup can sweep while this caller has the entry and has not taken the gate yet.
            BeforeWaiting?.Invoke();
            await entry.Gate.WaitAsync(token);
            try
            {
                if (Fresh(entry) is { } ready)
                {
                    return ready;
                }

                var generation = Volatile.Read(ref entry.Generation);
                var addresses = await LookupAsync(host, token);
                if (Caches && Volatile.Read(ref entry.Generation) == generation)
                {
                    Volatile.Write(ref entry.Current, new Snapshot(addresses, _clock.GetTimestamp(), generation));
                }

                return addresses;
            }
            finally
            {
                entry.Gate.Release();
            }
        }
        finally
        {
            Release(host, entry);
        }
    }

    /// <summary>
    /// Drops one name so its next lookup asks DNS again. Other names keep their answers. Open HTTP sockets stay;
    /// <see cref="RetireSockets"/> drops those, and only an edit or removal does that.
    /// </summary>
    public void Invalidate(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || IPAddress.TryParse(host, out _))
        {
            return;
        }

        lock (_entries)
        {
            if (_entries.Remove(host, out var entry))
            {
                Interlocked.Increment(ref entry.Generation);
                Volatile.Write(ref entry.Current, null);
            }

            SweepUnlocked();
        }
    }

    /// <summary>
    /// Drops pooled HTTP sockets for every host. Tests use this. An edit uses <see cref="RetireSockets(IEnumerable{string})"/>
    /// so another console keeps the connections that match its last status.
    /// </summary>
    public void RetireSockets()
    {
        lock (_generations)
        {
            _floor = ++_handlerGeneration;
            _hostGeneration.Clear();
        }
    }

    /// <summary>Drops pooled HTTP sockets for these hosts only. Other hosts keep theirs.</summary>
    public void RetireSockets(IEnumerable<string> hosts)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        var names = hosts.Where(static host => !string.IsNullOrWhiteSpace(host)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (names.Length == 0)
        {
            return;
        }

        lock (_generations)
        {
            var generation = ++_handlerGeneration;
            foreach (var name in names)
            {
                _hostGeneration[name] = generation;
            }
        }
    }

    /// <summary>
    /// Drops the cached answers and the HTTP sockets of the consoles being edited or removed. Called before the
    /// registry publishes the replacement, and only for those consoles' hosts.
    /// </summary>
    public void DropDestinations(PS5Options? previous, PS5Options? current, IEnumerable<PS5Options>? unchanged = null)
    {
        var hosts = new[] { previous, current }.OfType<PS5Options>().SelectMany(Names)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Either role can overlap: a submitted manager URL may name another console's primary host.
        hosts.ExceptWith((unchanged ?? []).SelectMany(Names));
        foreach (var host in hosts)
        {
            Invalidate(host);
        }

        RetireSockets(hosts);
    }

    /// <summary>
    /// The first direct connection chooses the peer. Proxy routing happens before any origin lookup.
    /// </summary>
    public async Task RunWithHostAsync(string host, Func<Task> action, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentNullException.ThrowIfNull(action);
        token.ThrowIfCancellationRequested();
        using var pin = HoldHost(host);
        await action();
    }

    internal HostPin HoldHost(string host)
    {
        var pin = new HostPin(new UriBuilder("http", host).Uri.IdnHost, _held);
        _held.Value = pin;
        return pin;
    }

    internal HostPin? HeldFor(string host) =>
        _held.Value is { } pin && pin.Matches(host) ? pin : null;

    /// <summary>Drops the console host and a Payload Manager host when that URL names a different machine.</summary>
    public void Invalidate(PS5Options options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Invalidate(options.Host);
        if (string.IsNullOrWhiteSpace(options.PayloadManagerUrl)
            || !Uri.TryCreate(options.PayloadManagerUrl.Trim(), UriKind.Absolute, out var uri)
            || string.IsNullOrEmpty(uri.IdnHost))
        {
            return;
        }

        Invalidate(uri.IdnHost);
    }

    public ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token) =>
        ConnectAsync(context, token, null);

    internal async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token, HostPin? pin)
    {
        var endpoint = context.DnsEndPoint;
        var pinned = pin?.Matches(endpoint.Host) == true;
        if (pin is not null && !pinned)
        {
            // The proxy can resolve the origin, but its address cannot verify a destructive FTP operation.
            pin.Indirect = true;
        }

        IPAddress[] addresses = pinned && pin!.Address is { } peer ? [peer] : await ResolveAsync(endpoint.Host, token);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, token);
            if (pinned && socket.RemoteEndPoint is IPEndPoint remote)
            {
                pin!.Choose(remote.Address);
            }

            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task ConnectTcpAsync(TcpClient client, string host, int port, CancellationToken token)
    {
        var addresses = await ResolveAsync(host, token);
        await client.ConnectAsync(addresses, port, token);
    }

    /// <summary>
    /// A pooled handler that connects through this cache and drops its sockets when a name is invalidated.
    /// The caller owns the handler. <paramref name="configure"/> runs for each new pool; the cache's connect
    /// callback is applied after it.
    /// </summary>
    public HttpMessageHandler CreatePooledHandler(Action<SocketsHttpHandler> configure) => new RetiringHandler(this, configure);

    /// <summary>A pooled handler that connects through this cache. The caller owns the handler.</summary>
    public SocketsHttpHandler CreateHandler() => CreateHandler(TimeSpan.FromMinutes(2));

    /// <summary>
    /// A handler that connects through this cache. A <paramref name="pooledConnectionLifetime"/> of
    /// <see cref="TimeSpan.Zero"/> opens a new socket for every request. The caller owns the handler.
    /// </summary>
    public SocketsHttpHandler CreateHandler(TimeSpan pooledConnectionLifetime) => new()
    {
        ConnectCallback = ConnectAsync,
        PooledConnectionLifetime = pooledConnectionLifetime,
    };

    public void Dispose()
    {
        lock (_entries)
        {
            foreach (var entry in _entries.Values)
            {
                entry.Gate.Dispose();
            }

            _entries.Clear();
        }
    }

    private bool Caches => Lifetime > TimeSpan.Zero;

    private IPAddress[]? Fresh(Entry entry)
    {
        if (!Caches)
        {
            return null;
        }

        var current = Volatile.Read(ref entry.Current);
        if (current is null || current.Generation != Volatile.Read(ref entry.Generation))
        {
            return null;
        }

        return _clock.GetElapsedTime(current.Timestamp) < Lifetime ? current.Addresses : null;
    }

    private Entry EntryFor(string host)
    {
        lock (_entries)
        {
            SweepUnlocked();
            if (!_entries.TryGetValue(host, out var entry))
            {
                _entries.Add(host, entry = new Entry());
            }

            entry.Borrowers++;
            return entry;
        }
    }

    private void Release(string host, Entry entry)
    {
        lock (_entries)
        {
            entry.Borrowers--;
            if (entry.Borrowers == 0
                && Fresh(entry) is null
                && _entries.TryGetValue(host, out var current)
                && current == entry)
            {
                _entries.Remove(host);
            }
        }
    }

    /// <summary>Drops names nobody is using and that have no live answer. The caller holds <see cref="_entries"/>.</summary>
    private void SweepUnlocked()
    {
        List<string>? stale = null;
        foreach (var pair in _entries)
        {
            if (pair.Value.Borrowers == 0 && Fresh(pair.Value) is null)
            {
                (stale ??= []).Add(pair.Key);
            }
        }

        if (stale is null)
        {
            return;
        }

        foreach (var host in stale)
        {
            _entries.Remove(host);
        }
    }

    private async Task<IPAddress[]> LookupAsync(string host, CancellationToken token)
    {
        IPAddress[] v4;
        try
        {
            v4 = await _lookup(host, AddressFamily.InterNetwork, token).WaitAsync(token);
        }
        catch (SocketException ex) when (IsMissingAddress(ex))
        {
            v4 = [];
        }

        if (v4.Length > 0)
        {
            return v4;
        }

        token.ThrowIfCancellationRequested();
        var v6 = await _lookup(host, AddressFamily.InterNetworkV6, token).WaitAsync(token);
        if (v6.Length == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        return v6;
    }

    /// <summary>No A record, or this machine has no IPv4. Anything else (a resolver that did not answer) is not hidden behind a second query.</summary>
    private static bool IsMissingAddress(SocketException exception) =>
        exception.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.AddressFamilyNotSupported;

    private static IEnumerable<string> Names(PS5Options options)
    {
        if (!string.IsNullOrWhiteSpace(options.Host))
        {
            yield return options.Host.Trim();
            if (Uri.TryCreate($"http://{options.Host.Trim()}/", UriKind.Absolute, out var origin))
            {
                yield return origin.IdnHost;
            }
        }

        if (!string.IsNullOrWhiteSpace(options.PayloadManagerUrl)
            && Uri.TryCreate(options.PayloadManagerUrl.Trim(), UriKind.Absolute, out var uri)
            && !string.IsNullOrEmpty(uri.IdnHost))
        {
            yield return uri.IdnHost;
        }
    }

    private static Task<IPAddress[]> SystemLookup(string host, AddressFamily family, CancellationToken token) =>
        Dns.GetHostAddressesAsync(host, family, token);

    internal sealed class HostPin(string host, AsyncLocal<HostPin?> scope) : IDisposable
    {
        private readonly HostPin? _previous = scope.Value;
        private IPAddress? _address;
        public volatile bool Indirect;
        public IPAddress? Address => Volatile.Read(ref _address);
        public bool Matches(string name) => host.Equals(name, StringComparison.OrdinalIgnoreCase);
        public void Dispose() => scope.Value = _previous;

        public void Choose(IPAddress address)
        {
            address = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            if (Interlocked.CompareExchange(ref _address, address, null) is { } chosen && !chosen.Equals(address))
            {
                throw new IOException("The console peer changed during the command.");
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public Snapshot? Current;

        public int Generation;

        public int Borrowers;
    }

    private sealed class Snapshot(IPAddress[] addresses, long timestamp, int generation)
    {
        public IPAddress[] Addresses { get; } = addresses;

        public long Timestamp { get; } = timestamp;

        public int Generation { get; } = generation;
    }
}
