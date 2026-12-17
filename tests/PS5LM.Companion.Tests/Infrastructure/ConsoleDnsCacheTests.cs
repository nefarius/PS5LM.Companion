using System.Net;
using System.Net.Sockets;

using PS5LM.Companion.Infrastructure;

namespace PS5LM.Companion.Tests.Infrastructure;

public sealed class ConsoleDnsCacheTests
{
    private sealed class Clock : TimeProvider
    {
        public long Seconds { get; set; }

        public override long GetTimestamp() => Seconds * TimestampFrequency;
    }

    [Fact]
    public async Task Parallel_lookups_share_an_answer_until_it_expires()
    {
        var clock = new Clock();
        var pending = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var cache = new ConsoleDnsCache(clock, TimeSpan.FromSeconds(30), (_, family, _) =>
        {
            Assert.Equal(AddressFamily.InterNetwork, family);
            return ++calls == 1 ? pending.Task : Task.FromResult<IPAddress[]>([IPAddress.Loopback]);
        });

        var probes = Enumerable.Range(0, 10).Select(_ => cache.ResolveAsync("ps5.lan", CancellationToken.None)).ToArray();
        pending.SetResult([IPAddress.IPv6Loopback, IPAddress.Loopback]);
        Assert.All(await Task.WhenAll(probes), result => Assert.Equal(2, result.Length));
        clock.Seconds = 29;
        Assert.Equal(2, (await cache.ResolveAsync("PS5.lan", CancellationToken.None)).Length);
        Assert.Equal(1, calls);
        clock.Seconds = 30;
        Assert.Equal(IPAddress.Loopback, Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Ipv6_is_queried_only_when_ipv4_has_no_address()
    {
        var families = new List<AddressFamily>();
        var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.FromMinutes(5), (_, family, _) =>
        {
            families.Add(family);
            if (family == AddressFamily.InterNetwork)
            {
                throw new SocketException((int)SocketError.NoData);
            }

            return Task.FromResult<IPAddress[]>([IPAddress.IPv6Loopback]);
        });

        Assert.Equal(IPAddress.IPv6Loopback, Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));
        Assert.Equal(IPAddress.IPv6Loopback, Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));
        Assert.Equal([AddressFamily.InterNetwork, AddressFamily.InterNetworkV6], families);
    }

    [Fact]
    public async Task An_empty_ipv4_answer_falls_back_to_ipv6()
    {
        var families = new List<AddressFamily>();
        var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.FromMinutes(5), (_, family, _) =>
        {
            families.Add(family);
            return Task.FromResult(family == AddressFamily.InterNetwork ? Array.Empty<IPAddress>() : new[] { IPAddress.IPv6Loopback });
        });

        Assert.Equal(IPAddress.IPv6Loopback, Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));
        Assert.Equal([AddressFamily.InterNetwork, AddressFamily.InterNetworkV6], families);
    }

    [Fact]
    public async Task A_resolver_failure_is_not_followed_by_an_ipv6_query_and_is_not_cached()
    {
        var families = new List<AddressFamily>();
        var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.FromMinutes(5), (_, family, _) =>
        {
            families.Add(family);
            throw new SocketException((int)SocketError.TimedOut);
        });

        var error = await Assert.ThrowsAsync<SocketException>(() => cache.ResolveAsync("ps5.lan", CancellationToken.None));
        await Assert.ThrowsAsync<SocketException>(() => cache.ResolveAsync("ps5.lan", CancellationToken.None));

        Assert.Equal(SocketError.TimedOut, error.SocketErrorCode);
        Assert.Equal([AddressFamily.InterNetwork, AddressFamily.InterNetwork], families);
    }

    [Fact]
    public async Task A_name_with_no_address_is_not_cached()
    {
        var calls = 0;
        var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.FromMinutes(5), (_, _, _) =>
        {
            calls++;
            return Task.FromResult(Array.Empty<IPAddress>());
        });

        await Assert.ThrowsAsync<SocketException>(() => cache.ResolveAsync("ps5.lan", CancellationToken.None));
        await Assert.ThrowsAsync<SocketException>(() => cache.ResolveAsync("ps5.lan", CancellationToken.None));
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task Zero_lifetime_resolves_every_call()
    {
        var calls = 0;
        var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.Zero, (_, family, _) =>
        {
            Assert.Equal(AddressFamily.InterNetwork, family);
            calls++;
            return Task.FromResult<IPAddress[]>([IPAddress.Loopback]);
        });

        Assert.Equal(IPAddress.Loopback, Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));
        Assert.Equal(IPAddress.Loopback, Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Invalidate_drops_one_name()
    {
        var calls = 0;
        var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.FromMinutes(5), (host, _, _) =>
            Task.FromResult<IPAddress[]>([IPAddress.Parse(host == "other.lan" ? "192.0.2.2" : $"192.0.2.{++calls}")]));

        Assert.Equal(IPAddress.Parse("192.0.2.1"), Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));
        Assert.Equal(IPAddress.Parse("192.0.2.2"), Assert.Single(await cache.ResolveAsync("other.lan", CancellationToken.None)));
        cache.Invalidate("PS5.LAN");
        Assert.Equal(IPAddress.Parse("192.0.2.2"), Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));
        Assert.Equal(IPAddress.Parse("192.0.2.2"), Assert.Single(await cache.ResolveAsync("other.lan", CancellationToken.None)));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Literals_bypass_dns()
    {
        var calls = 0;
        var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.FromMinutes(5), (_, _, _) =>
        {
            calls++;
            return Task.FromResult<IPAddress[]>([IPAddress.Loopback]);
        });

        Assert.Equal(IPAddress.Loopback, Assert.Single(await cache.ResolveAsync("127.0.0.1", CancellationToken.None)));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Cancellation_releases_the_gate_when_the_lookup_ignores_the_token()
    {
        var pending = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.FromMinutes(5), (_, _, _) =>
            ++calls == 1 ? pending.Task : Task.FromResult<IPAddress[]>([IPAddress.Loopback]));
        using var caller = new CancellationTokenSource();
        var first = cache.ResolveAsync("ps5.lan", caller.Token);
        caller.Cancel();

        var limit = TimeSpan.FromSeconds(5);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(limit));
        var retry = await cache.ResolveAsync("ps5.lan", CancellationToken.None).WaitAsync(limit);
        Assert.Equal(IPAddress.Loopback, Assert.Single(retry));
        pending.SetResult([IPAddress.IPv6Loopback]);
        Assert.Equal(IPAddress.Loopback, Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));
        Assert.Equal(2, calls);
    }
}
