using System.Net;
using PS5LM.Companion.Infrastructure.Http;
using System.Net.Sockets;
using System.Text;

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
    public async Task A_lookup_that_has_not_taken_the_gate_is_not_swept()
    {
        var calls = 0;
        var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.FromMinutes(5), (host, _, _) =>
        {
            if (host == "ps5.lan")
            {
                calls++;
            }

            return Task.FromResult<IPAddress[]>([IPAddress.Loopback]);
        });
        cache.BeforeWaiting = () =>
        {
            cache.BeforeWaiting = null;
            cache.ResolveAsync("other.lan", CancellationToken.None).GetAwaiter().GetResult();
            cache.ResolveAsync("ps5.lan", CancellationToken.None).GetAwaiter().GetResult();
        };

        Assert.Equal(IPAddress.Loopback, Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));
        Assert.Equal(1, calls);
        Assert.Equal(2, cache.RetainedHosts);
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

    [Fact]
    public async Task Failed_canceled_and_invalidated_names_are_not_retained()
    {
        var pending = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.FromMinutes(5), (host, _, _) =>
            host == "wait.lan"
                ? pending.Task
                : host == "keep.lan"
                    ? Task.FromResult<IPAddress[]>([IPAddress.Loopback])
                    : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.TimedOut)));

        await Assert.ThrowsAsync<SocketException>(() => cache.ResolveAsync("miss.lan", CancellationToken.None));
        using var canceled = new CancellationTokenSource();
        var waiting = cache.ResolveAsync("wait.lan", canceled.Token);
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        pending.SetResult([IPAddress.Loopback]);
        Assert.Equal(0, cache.RetainedHosts);

        Assert.Equal(IPAddress.Loopback, Assert.Single(await cache.ResolveAsync("keep.lan", CancellationToken.None)));
        Assert.Equal(1, cache.RetainedHosts);
        cache.Invalidate("keep.lan");
        Assert.Equal(0, cache.RetainedHosts);
        Assert.Equal(0, cache.HandlerGeneration);
        cache.RetireSockets();
        Assert.Equal(1, cache.HandlerGeneration);
    }

    [Fact]
    public async Task An_expired_answer_is_dropped()
    {
        var clock = new Clock();
        var cache = new ConsoleDnsCache(clock, TimeSpan.FromSeconds(30), (_, _, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]));

        Assert.Equal(IPAddress.Loopback, Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));
        clock.Seconds = 30;
        Assert.Equal(IPAddress.Loopback, Assert.Single(await cache.ResolveAsync("other.lan", CancellationToken.None)));

        Assert.Equal(1, cache.RetainedHosts);
    }

    [Fact]
    public async Task Zero_lifetime_does_not_retain_the_name()
    {
        var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.Zero, (_, _, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]));

        Assert.Equal(IPAddress.Loopback, Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));
        Assert.Equal(0, cache.RetainedHosts);
    }

    [Fact]
    public async Task Invalidation_opens_a_new_socket()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var accepted = 0;
        var workers = new List<Task>();
        var serving = Task.Run(() => AcceptAsync(listener, () => Interlocked.Increment(ref accepted), stop.Token, workers));
        var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.FromMinutes(5), (_, _, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]));
        using var handler = cache.CreatePooledHandler(sockets =>
        {
            sockets.UseProxy = false;
            sockets.PooledConnectionLifetime = TimeSpan.FromMinutes(2);
        });
        using var client = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri($"http://ps5.lan:{port}/"), Timeout = TimeSpan.FromSeconds(2) };

        try
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("metrics")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("metrics")).StatusCode);
            Assert.Equal(1, Volatile.Read(ref accepted));

            cache.RetireSockets();
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("metrics")).StatusCode);
            Assert.Equal(2, Volatile.Read(ref accepted));
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await serving;
            await Task.WhenAll(workers);
        }
    }

    [Fact]
    public async Task Retiring_one_host_leaves_another_hosts_socket_open()
    {
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        var firstPort = ((IPEndPoint)first.LocalEndpoint).Port;
        var secondPort = ((IPEndPoint)second.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var acceptedFirst = 0;
        var acceptedSecond = 0;
        var firstWorkers = new List<Task>();
        var secondWorkers = new List<Task>();
        var servingFirst = Task.Run(() => AcceptAsync(first, () => Interlocked.Increment(ref acceptedFirst), stop.Token, firstWorkers));
        var servingSecond = Task.Run(() => AcceptAsync(second, () => Interlocked.Increment(ref acceptedSecond), stop.Token, secondWorkers));
        var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.FromMinutes(5), (_, _, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]));
        using var handler = cache.CreatePooledHandler(sockets =>
        {
            sockets.UseProxy = false;
            sockets.PooledConnectionLifetime = TimeSpan.FromMinutes(2);
        });
        using var ps5 = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri($"http://ps5.lan:{firstPort}/"), Timeout = TimeSpan.FromSeconds(2) };
        using var other = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri($"http://other.lan:{secondPort}/"), Timeout = TimeSpan.FromSeconds(2) };

        try
        {
            Assert.Equal(HttpStatusCode.OK, (await ps5.GetAsync("metrics")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("metrics")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await ps5.GetAsync("metrics")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("metrics")).StatusCode);
            Assert.Equal(1, Volatile.Read(ref acceptedFirst));
            Assert.Equal(1, Volatile.Read(ref acceptedSecond));

            cache.RetireSockets(["ps5.lan"]);
            Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("metrics")).StatusCode);
            Assert.Equal(1, Volatile.Read(ref acceptedSecond));
            Assert.Equal(HttpStatusCode.OK, (await ps5.GetAsync("metrics")).StatusCode);
            Assert.Equal(2, Volatile.Read(ref acceptedFirst));
        }
        finally
        {
            await stop.CancelAsync();
            first.Stop();
            second.Stop();
            await Task.WhenAll(servingFirst, servingSecond);
            await Task.WhenAll(firstWorkers.Concat(secondWorkers));
        }
    }

    [Fact]
    public async Task Direct_verification_requires_the_model_seen_through_the_proxy()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = new Uri($"http://console.invalid:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        using var stop = new CancellationTokenSource();
        var workers = new List<Task>();
        var serving = AcceptAsync(listener, () => { }, stop.Token, workers);
        using var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.Zero, (_, _, _) =>
            Task.FromResult<IPAddress[]>([IPAddress.Loopback]));
        try
        {
            Assert.Null(await LlamaServerProbe.VerifyDirectAsync(cache, origin, "other.gguf", stop.Token));
            Assert.Equal(IPAddress.Loopback, await LlamaServerProbe.VerifyDirectAsync(cache, origin, "a.gguf", stop.Token));
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await serving;
            await Task.WhenAll(workers);
        }
    }

    [Fact]
    public async Task Held_proxy_request_does_not_resolve_the_origin()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var workers = new List<Task>();
        var serving = AcceptAsync(listener, () => { }, stop.Token, workers);
        using var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.Zero, (_, _, _) =>
            throw new InvalidOperationException("Only the proxy knows the origin."));
        using var client = new HttpClient(cache.CreatePooledHandler(sockets =>
            sockets.Proxy = new WebProxy($"http://127.0.0.1:{port}"))) { Timeout = TimeSpan.FromSeconds(3) };
        try
        {
            await cache.RunWithHostAsync("console.invalid", async () =>
            {
                using var response = await client.GetAsync("http://console.invalid/api/library");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }, CancellationToken.None);
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await serving;
            await Task.WhenAll(workers);
        }
    }

    [Fact]
    public async Task A_held_host_stays_on_its_address_after_that_host_is_retired()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var accepted = 0;
        var workers = new List<Task>();
        var serving = Task.Run(() => AcceptAsync(listener, () => Interlocked.Increment(ref accepted), stop.Token, workers));
        var loopback = true;
        var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.FromMinutes(5), (_, _, _) =>
            Task.FromResult<IPAddress[]>([loopback ? IPAddress.Loopback : IPAddress.Parse("192.0.2.1")]));
        using var handler = cache.CreatePooledHandler(sockets =>
        {
            sockets.UseProxy = false;
            sockets.PooledConnectionLifetime = TimeSpan.FromMinutes(2);
        });
        using var client = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri($"http://ps5.lan:{port}/"), Timeout = TimeSpan.FromSeconds(2) };

        try
        {
            var probe = new LlamaServerProbe(Refit.RestService.For<ILlamaServerApi>(client));
            var status = await probe.ProbeAsync(CancellationToken.None);
            Assert.Equal("a.gguf", status.LoadedModel);
            Assert.Equal("127.0.0.1", status.PeerAddress);
            await cache.RunWithHostAsync("ps5.lan", async () =>
            {
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("library")).StatusCode);
                Assert.Equal(2, Volatile.Read(ref accepted));
                loopback = false;
                cache.Invalidate("ps5.lan");
                cache.RetireSockets(["ps5.lan"]);

                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("metrics")).StatusCode);
                Assert.Equal(3, Volatile.Read(ref accepted));
            }, CancellationToken.None);
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await serving;
            await Task.WhenAll(workers);
        }
    }

    private static async Task AcceptAsync(TcpListener listener, Action accepted, CancellationToken cancellationToken, List<Task> workers)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken);
                accepted();
                workers.Add(Task.Run(() => ServeAsync(client, cancellationToken), CancellationToken.None));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The listener was stopped.
        }
    }

    private static async Task ServeAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using var _ = client;
        var stream = client.GetStream();
        var buffer = new byte[2048];
        var pending = new List<byte>();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    return;
                }

                pending.AddRange(buffer.AsSpan(0, read).ToArray());
                var text = Encoding.ASCII.GetString(pending.ToArray());
                var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end < 0)
                {
                    continue;
                }

                var body = text.StartsWith("GET /v1/models ", StringComparison.Ordinal)
                    ? """{"data":[{"id":"a.gguf"}]}"""
                    : "tokens_predicted_total 1\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: keep-alive\r\n\r\n{body}"), cancellationToken);
                pending = [.. Encoding.ASCII.GetBytes(text[(end + 4)..])];
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The client or the test closed the socket.
        }
    }
}
