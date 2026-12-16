using System.Net;
using System.Net.Sockets;

namespace PS5LM.Companion.Infrastructure;

/// <summary>Share successful lookups across short-lived console connections, including parallel status probes.</summary>
internal sealed class ConsoleDnsCache(TimeProvider clock, Func<string, CancellationToken, Task<IPAddress[]>> lookup)
{
    internal static ConsoleDnsCache Shared { get; } = new(TimeProvider.System, Dns.GetHostAddressesAsync);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1);
        public IPAddress[] Addresses { get; set; } = [];
        public long Timestamp { get; set; }
    }

    internal async Task<IPAddress[]> ResolveAsync(string host, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IPAddress.TryParse(host, out var address))
        {
            return [address];
        }

        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(host, out entry!))
            {
                // Bound retained names even when consoles are repeatedly reconfigured.
                if (_entries.Count >= 256)
                {
                    _entries.Clear();
                }

                _entries.Add(host, entry = new Entry());
            }
        }

        await entry.Gate.WaitAsync(token);
        try
        {
            if (entry.Addresses.Length == 0 || clock.GetElapsedTime(entry.Timestamp) >= TimeSpan.FromSeconds(30))
            {
                var addresses = await lookup(host, token).WaitAsync(token);
                if (addresses.Length == 0)
                {
                    throw new SocketException((int)SocketError.HostNotFound);
                }

                entry.Addresses = addresses;
                entry.Timestamp = clock.GetTimestamp();
            }

            return entry.Addresses;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    internal async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = await ResolveAsync(endpoint.Host, token);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
