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
    public async Task ParallelProbesShareAnAnswerUntilAbsoluteExpiry()
    {
        var clock = new Clock();
        var pending = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var cache = new ConsoleDnsCache(clock, (_, _) =>
            ++calls == 1 ? pending.Task : Task.FromResult<IPAddress[]>([IPAddress.Loopback]));

        var probes = Enumerable.Range(0, 10).Select(_ => cache.ResolveAsync("ps5.lan", default)).ToArray();
        pending.SetResult([IPAddress.IPv6Loopback, IPAddress.Loopback]);
        Assert.All(await Task.WhenAll(probes), result => Assert.Equal(2, result.Length));
        clock.Seconds = 29;
        Assert.Equal(2, (await cache.ResolveAsync("PS5.lan", default)).Length);
        Assert.Equal(1, calls);
        clock.Seconds = 30;
        Assert.Equal(IPAddress.Loopback, Assert.Single(await cache.ResolveAsync("ps5.lan", default)));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task FiveConsolesAtThreeSecondIntervalsResolveTwiceEachPerMinute()
    {
        var clock = new Clock();
        var calls = 0;
        var cache = new ConsoleDnsCache(clock, (_, _) =>
        {
            calls++;
            return Task.FromResult<IPAddress[]>([IPAddress.Loopback]);
        });

        for (clock.Seconds = 0; clock.Seconds < 60; clock.Seconds += 3)
        {
            for (var console = 0; console < 5; console++)
            {
                for (var connection = 0; connection < 10; connection++)
                {
                    await cache.ResolveAsync($"ps5-{console}.lan", default);
                }
            }
        }

        Assert.Equal(10, calls);
    }

    [Fact]
    public async Task LiteralsBypassDnsAndFailuresAreRetried()
    {
        var calls = 0;
        var cache = new ConsoleDnsCache(TimeProvider.System, (_, _) =>
            ++calls == 1 ? throw new SocketException() : Task.FromResult<IPAddress[]>([IPAddress.Loopback]));
        Assert.Equal(IPAddress.Loopback, Assert.Single(await cache.ResolveAsync("127.0.0.1", default)));
        await Assert.ThrowsAsync<SocketException>(() => cache.ResolveAsync("ps5.lan", default));
        Assert.Single(await cache.ResolveAsync("ps5.lan", default));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CancellationReleasesGateEvenWhenLookupIgnoresToken()
    {
        var pending = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var cache = new ConsoleDnsCache(TimeProvider.System, (_, _) =>
            ++calls == 1 ? pending.Task : Task.FromResult<IPAddress[]>([IPAddress.Loopback]));
        using var caller = new CancellationTokenSource();
        var first = cache.ResolveAsync("ps5.lan", caller.Token);
        caller.Cancel();

        var limit = TimeSpan.FromSeconds(5);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(limit));
        var retry = await cache.ResolveAsync("ps5.lan", default).WaitAsync(limit);
        Assert.Equal(IPAddress.Loopback, Assert.Single(retry));
        pending.SetResult([IPAddress.IPv6Loopback]);
        Assert.Equal(IPAddress.Loopback, Assert.Single(await cache.ResolveAsync("ps5.lan", default)));
        Assert.Equal(2, calls);
    }
}
