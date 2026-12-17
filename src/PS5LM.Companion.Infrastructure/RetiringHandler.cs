using System.Net.Http;

namespace PS5LM.Companion.Infrastructure;

/// <summary>
/// Pooled HTTP connections for console hosts. Retiring one host opens a new socket for that host only. A request
/// already on the old socket is left to finish. Command pins never share ordinary sockets.
/// </summary>
internal sealed class RetiringHandler : HttpMessageHandler
{
    private readonly ConsoleDnsCache _dns;
    private readonly Action<SocketsHttpHandler> _configure;
    private readonly object _gate = new();
    private readonly Dictionary<(int Generation, string Host), State> _pools = [];
    internal static readonly HttpRequestOptionsKey<string> Peer = new("PS5LM.Peer");
    private bool _direct;

    public RetiringHandler(ConsoleDnsCache dns, Action<SocketsHttpHandler> configure)
    {
        ArgumentNullException.ThrowIfNull(dns);
        ArgumentNullException.ThrowIfNull(configure);
        _dns = dns;
        _configure = configure;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var host = request.RequestUri!.IdnHost;
        var pin = _dns.HeldFor(host);
        var state = Borrow(host, pin);
        try
        {
            var response = await state.Invoker.SendAsync(request, cancellationToken);
            if (state.ObservedPeer is { } address)
            {
                request.Options.Set(Peer, address);
            }

            return response;
        }
        finally
        {
            state.Release();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var state in _pools.Values)
            {
                state.Retire();
            }

            _pools.Clear();
        }
    }

    private State Borrow(string host, ConsoleDnsCache.HostPin? pin)
    {
        lock (_gate)
        {
            // A held request must never borrow or seed an ordinary pool, even within one generation.
            if (pin is not null)
            {
                var isolated = Open(host, pin);
                isolated.Borrow();
                isolated.Retire();
                return isolated;
            }

            var key = (_dns.GenerationFor(host), host);
            if (_pools.TryGetValue(key, out var existing) && existing.MixedPeers)
            {
                _pools.Remove(key);
                existing.Retire();
            }

            if (!_pools.TryGetValue(key, out var state))
            {
                state = Open(host, null);
                _pools[key] = state;
            }

            foreach (var pair in _pools)
            {
                if (pair.Value != state && pair.Key.Generation != _dns.GenerationFor(pair.Key.Host))
                {
                    pair.Value.Retire();
                    _pools.Remove(pair.Key);
                }
            }

            state.Borrow();
            return state;
        }
    }

    /// <summary>Tests call this before the first request so a machine proxy cannot sit in front of the loopback listener.</summary>
    internal void UseDirectConnection()
    {
        lock (_gate)
        {
            if (_direct)
            {
                return;
            }

            _direct = true;
            foreach (var state in _pools.Values)
            {
                state.Retire();
            }

            _pools.Clear();
        }
    }

    private State Open(string host, ConsoleDnsCache.HostPin? pin)
    {
        var sockets = new SocketsHttpHandler();
        _configure(sockets);
        if (pin is not null)
        {
            sockets.AllowAutoRedirect = false;
        }
        if (_direct)
        {
            sockets.UseProxy = false;
        }

        var state = new State(new HttpMessageInvoker(sockets));
        sockets.ConnectCallback = async (context, token) =>
        {
            var stream = await _dns.ConnectAsync(context, token, pin);
            if (stream is System.Net.Sockets.NetworkStream network &&
                network.Socket.RemoteEndPoint is System.Net.IPEndPoint remote)
            {
                var ip = remote.Address;
                state.Observe(host.Equals(context.DnsEndPoint.Host, StringComparison.OrdinalIgnoreCase)
                    ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString()
                    : string.Empty);
            }

            return stream;
        };
        return state;
    }

    private sealed class State(HttpMessageInvoker invoker)
    {
        private int _users;
        private int _retired;
        private int _disposed;

        public HttpMessageInvoker Invoker { get; } = invoker;

        private string? _peer;
        public string? ObservedPeer => Volatile.Read(ref _peer);
        public volatile bool MixedPeers;

        public void Observe(string peer)
        {
            if (Interlocked.CompareExchange(ref _peer, peer, null) is { } previous && previous != peer)
            {
                Volatile.Write(ref _peer, string.Empty);
                MixedPeers = true;
            }
        }

        public void Borrow() => Interlocked.Increment(ref _users);

        public void Release()
        {
            if (Interlocked.Decrement(ref _users) == 0 && Volatile.Read(ref _retired) == 1)
            {
                DisposeOnce();
            }
        }

        public void Retire()
        {
            if (Interlocked.Exchange(ref _retired, 1) != 0)
            {
                return;
            }

            if (Volatile.Read(ref _users) == 0)
            {
                DisposeOnce();
            }
        }

        private void DisposeOnce()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Invoker.Dispose();
            }
        }
    }
}
