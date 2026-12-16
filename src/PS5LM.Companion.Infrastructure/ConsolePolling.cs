using System.Net;

using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Status;

namespace PS5LM.Companion.Infrastructure;

/// <summary>One background refresh owns its DNS answers and sockets. Commands use the ordinary clients.</summary>
public static class ConsolePolling
{
    private static readonly AsyncLocal<Scope?> Polling = new();
    internal static ConsoleDnsCache? Current => Polling.Value?.Cache;

    public static Task<CompanionStatus> RefreshAsync(CompanionStatusService status, CancellationToken token) =>
        RunAsync(() => status.RefreshAsync(token));

    internal static async Task<T> RunAsync<T>(Func<Task<T>> refresh,
        Func<string, CancellationToken, Task<IPAddress[]>>? lookup = null)
    {
        var previous = Polling.Value;
        using var scope = new Scope(new ConsoleDnsCache(TimeProvider.System, lookup ?? Dns.GetHostAddressesAsync));
        Polling.Value = scope;
        try
        {
            return await refresh();
        }
        finally
        {
            Polling.Value = previous;
        }
    }

    private sealed class Scope(ConsoleDnsCache cache) : IDisposable
    {
        public ConsoleDnsCache Cache => cache;
        private readonly Dictionary<HttpHandler, HttpMessageInvoker> _clients = [];

        public HttpMessageInvoker Client(HttpHandler handler)
        {
            lock (_clients)
            {
                if (!_clients.TryGetValue(handler, out var client))
                {
                    client = new HttpMessageInvoker(handler.CreatePollingHandler(cache));
                    _clients.Add(handler, client);
                }

                return client;
            }
        }

        public void Dispose()
        {
            foreach (var client in _clients.Values)
            {
                client.Dispose();
            }
        }
    }

    // Route before pool checkout so a new poll cannot reuse a socket to the previous peer.
    internal static HttpMessageHandler CreateHandler() => new HttpHandler
    {
        InnerHandler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) }
    };

    internal sealed class HttpHandler : DelegatingHandler
    {
        internal Func<ConsoleDnsCache, HttpMessageHandler> CreatePollingHandler { get; init; } =
            cache => new SocketsHttpHandler { ConnectCallback = cache.ConnectAsync };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Polling.Value is { } scope && request.Method == HttpMethod.Get
                ? scope.Client(this).SendAsync(request, cancellationToken)
                : base.SendAsync(request, cancellationToken);
    }
}
