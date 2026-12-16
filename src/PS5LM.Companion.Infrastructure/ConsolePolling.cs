using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Status;

namespace PS5LM.Companion.Infrastructure;

/// <summary>Only the background monitor can opt into cached DNS. Command-triggered refreshes resolve normally.</summary>
public static class ConsolePolling
{
    private static readonly AsyncLocal<bool> Polling = new();
    internal static bool Active => Polling.Value;

    public static Task<CompanionStatus> RefreshAsync(CompanionStatusService status, CancellationToken token) =>
        RunAsync(() => status.RefreshAsync(token));

    internal static async Task<T> RunAsync<T>(Func<Task<T>> refresh)
    {
        var previous = Polling.Value;
        Polling.Value = true;
        try
        {
            return await refresh();
        }
        finally
        {
            Polling.Value = previous;
        }
    }
}

/// <summary>Choose before pool checkout. A fresh DNS lookup alone cannot prevent reuse of a polling socket.</summary>
internal sealed class ConsoleHttpHandler(HttpMessageHandler direct, HttpMessageHandler polling) : HttpMessageHandler
{
    private readonly HttpMessageInvoker _direct = new(direct);
    private readonly HttpMessageInvoker _polling = new(polling);

    public ConsoleHttpHandler() : this(
        new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) },
        new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromSeconds(30),
            ConnectCallback = ConsoleDnsCache.Shared.ConnectAsync
        })
    {
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        (ConsolePolling.Active && request.Method == HttpMethod.Get ? _polling : _direct)
            .SendAsync(request, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _direct.Dispose();
            _polling.Dispose();
        }

        base.Dispose(disposing);
    }
}
