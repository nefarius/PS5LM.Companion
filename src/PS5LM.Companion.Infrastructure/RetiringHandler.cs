using System.Net.Http;

namespace PS5LM.Companion.Infrastructure;

/// <summary>
/// Pooled HTTP connections for console hosts. Retiring one host opens a new socket for that host only. A request
/// already on the old socket is left to finish, and a launch that pinned the host stays on the pool it started with.
/// </summary>
internal sealed class RetiringHandler : HttpMessageHandler
{
    private readonly ConsoleDnsCache _dns;
    private readonly Action<SocketsHttpHandler> _configure;
    private readonly object _gate = new();
    private readonly Dictionary<int, State> _pools = [];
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
        _dns.Stamp(request);
        var state = Borrow(request.RequestUri?.IdnHost ?? string.Empty);
        try
        {
            return await state.Invoker.SendAsync(request, cancellationToken);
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

    private State Borrow(string host)
    {
        lock (_gate)
        {
            var generation = _dns.HeldGeneration(host);
            if (!_pools.TryGetValue(generation, out var state))
            {
                state = Open(generation);
                _pools[generation] = state;
            }

            List<int>? drop = null;
            foreach (var pair in _pools)
            {
                if (pair.Key != generation && !_dns.GenerationLive(pair.Key))
                {
                    (drop ??= []).Add(pair.Key);
                }
            }

            if (drop is not null)
            {
                foreach (var key in drop)
                {
                    _pools[key].Retire();
                    _pools.Remove(key);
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

    private State Open(int generation)
    {
        var sockets = new SocketsHttpHandler();
        _configure(sockets);
        if (_direct)
        {
            sockets.UseProxy = false;
        }

        sockets.ConnectCallback = _dns.ConnectAsync;
        return new State(new HttpMessageInvoker(sockets), generation);
    }

    private sealed class State(HttpMessageInvoker invoker, int generation)
    {
        private int _users;
        private int _retired;
        private int _disposed;

        public HttpMessageInvoker Invoker { get; } = invoker;

        public int Generation { get; } = generation;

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
