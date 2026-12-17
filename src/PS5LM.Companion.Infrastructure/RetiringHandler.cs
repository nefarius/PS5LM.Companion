using System.Net.Http;

namespace PS5LM.Companion.Infrastructure;

/// <summary>
/// Pooled HTTP connections for console hosts. When <see cref="ConsoleDnsCache"/> drops a name, the next request
/// opens a new socket instead of reusing one that still points at the previous address. A request already on the
/// old socket is left to finish.
/// </summary>
internal sealed class RetiringHandler : HttpMessageHandler
{
    private readonly ConsoleDnsCache _dns;
    private readonly Action<SocketsHttpHandler> _configure;
    private readonly object _gate = new();
    private State _current;
    private bool _direct;

    public RetiringHandler(ConsoleDnsCache dns, Action<SocketsHttpHandler> configure)
    {
        ArgumentNullException.ThrowIfNull(dns);
        ArgumentNullException.ThrowIfNull(configure);
        _dns = dns;
        _configure = configure;
        _current = Open(dns.HandlerGeneration);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var state = Borrow();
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
            _current.Retire();
        }
    }

    private State Borrow()
    {
        lock (_gate)
        {
            var generation = _dns.HandlerGeneration;
            if (_current.Generation != generation)
            {
                var previous = _current;
                _current = Open(generation);
                previous.Retire();
            }

            _current.Borrow();
            return _current;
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
            var previous = _current;
            _current = Open(_current.Generation);
            previous.Retire();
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
