using System.Net;
using System.Net.Sockets;

using Microsoft.Extensions.Logging.Abstractions;

using PS5LM.Companion.App.Monitoring;
using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Infrastructure;
using PS5LM.Companion.Infrastructure.Ftp;
using PS5LM.Companion.Infrastructure.Http;
using PS5LM.Companion.Infrastructure.Setup;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Infrastructure;

public sealed class ConsoleDnsSharingTests
{
    [Fact]
    public async Task Ftp_sessions_share_one_lookup()
    {
        await using var server = FtpsrvStandIn.Start();
        var calls = 0;
        using var cache = Cache((host, family) =>
        {
            calls++;
            Assert.Equal("ps5.lan", host);
            Assert.Equal(AddressFamily.InterNetwork, family);
            return [IPAddress.Loopback];
        });
        using var files = new FtpFileSystem(
            new PS5Options { Host = "ps5.lan", FtpPort = server.Port },
            NullLogger<FtpFileSystem>.Instance,
            cache);

        Assert.NotNull(await files.TryListAsync("/", CancellationToken.None));
        Assert.NotNull(await files.TryListAsync("/", CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_held_ftp_address_stays_after_the_cached_answer_is_dropped()
    {
        await using var server = FtpsrvStandIn.Start();
        var calls = 0;
        using var cache = Cache((_, _) =>
        {
            calls++;
            return calls == 1 ? [IPAddress.Loopback] : [IPAddress.Parse("192.0.2.1")];
        });
        using var files = new FtpFileSystem(
            new PS5Options { Host = "ps5.lan", FtpPort = server.Port },
            NullLogger<FtpFileSystem>.Instance,
            cache);

        await using var hold = await files.HoldAddressAsync(CancellationToken.None);
        Assert.NotNull(await files.TryListAsync("/", CancellationToken.None));
        cache.Invalidate("ps5.lan");

        Assert.NotNull(await files.TryListAsync("/", CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_held_upload_stays_on_the_peer_that_accepted_the_session()
    {
        await using var server = await FtpServerFixture.StartAsync();
        var calls = 0;
        using var cache = Cache((_, _) =>
        {
            calls++;
            return calls == 1 ? [IPAddress.Loopback] : [IPAddress.Parse("192.0.2.1")];
        });
        using var files = new FtpFileSystem(
            new PS5Options { Host = "ps5.lan", FtpPort = server.Port },
            NullLogger<FtpFileSystem>.Instance,
            cache);

        await using var hold = await files.HoldAddressAsync(CancellationToken.None);
        await using (var first = new MemoryStream("one"u8.ToArray()))
        {
            await files.UploadAsync(first, "/held-upload.bin", null, CancellationToken.None);
        }

        cache.Invalidate("ps5.lan");
        _ = await files.TrySetPermissionsAsync("/held-upload.bin", "755", CancellationToken.None);
        await using (var second = new MemoryStream("two"u8.ToArray()))
        {
            await files.UploadAsync(second, "/held-upload.bin", null, CancellationToken.None);
        }

        Assert.Equal(1, calls);
        Assert.Equal(["127.0.0.1"], files.PinnedTargets);
        Assert.Equal("two", await File.ReadAllTextAsync(server.Local("/held-upload.bin")));
    }

    [Fact]
    public async Task Independent_ftp_calls_do_not_inherit_or_change_a_commands_peer()
    {
        await using var server = FtpsrvStandIn.Start();
        var calls = 0;
        using var cache = Cache((_, _) =>
        {
            calls++;
            return [IPAddress.Loopback];
        });
        using var files = new FtpFileSystem(new PS5Options { Host = "ps5.lan", FtpPort = server.Port },
            NullLogger<FtpFileSystem>.Instance, cache);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var independent = Task.Run(async () =>
        {
            await start.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(files.PinnedTargets);
            Assert.NotNull(await files.TryListAsync("/", CancellationToken.None));
        });

        await using var hold = await files.HoldAddressAsync(CancellationToken.None);
        Assert.NotNull(await files.TryListAsync("/", CancellationToken.None));
        cache.Invalidate("ps5.lan");
        start.SetResult();
        await independent;
        Assert.Equal(2, calls);
        Assert.Equal(["127.0.0.1"], files.PinnedTargets);
    }

    [Fact]
    public async Task A_held_ftp_session_stays_on_the_peer_that_accepted_it()
    {
        await using var server = FtpsrvStandIn.Start();
        using var cache = Cache((_, _) => [IPAddress.Parse("127.0.0.2"), IPAddress.Loopback]);
        using var files = new FtpFileSystem(
            new PS5Options { Host = "ps5.lan", FtpPort = server.Port },
            NullLogger<FtpFileSystem>.Instance,
            cache);

        await using var hold = await files.HoldAddressAsync(CancellationToken.None);
        Assert.NotNull(await files.TryListAsync("/", CancellationToken.None));

        Assert.Equal([IPAddress.Loopback.ToString()], files.PinnedTargets);
        var status = CompanionStatus.Initial with
        {
            Lifecycle = CompanionLifecycle.Ready,
            LoadedModel = "a.gguf",
            LlamaPeerAddress = "127.0.0.1",
        };
        Assert.True(files.MatchesPeer(status));
        Assert.False(files.MatchesPeer(status with { LlamaPeerAddress = "127.0.0.2" }));
        Assert.False(files.MatchesPeer(status with { LlamaPeerAddress = null }));
        var unknown = CompanionStatus.Initial with { Lifecycle = CompanionLifecycle.AppAvailableNoModel };
        Assert.False(files.MatchesPeer(unknown));
        var running = PS5LM.Companion.Core.Status.AppControlEvaluator.Evaluate(
            [new(PS5LM.Companion.Core.Abstractions.AppProviderKind.VoidShell, true, "v", ["PPSA99575"], true, "PPSA99575", null)]);
        Assert.False(files.MatchesPeer(unknown with { AppControl = running }));
        var stopped = PS5LM.Companion.Core.Status.AppControlEvaluator.Evaluate(
            [new(PS5LM.Companion.Core.Abstractions.AppProviderKind.VoidShell, true, "v", ["PPSA99575"], true, null, null)]);
        Assert.True(files.MatchesPeer(unknown with { AppControl = stopped }));
        Assert.NotNull(await files.TryListAsync("/", CancellationToken.None));
    }

    [Fact]
    public async Task Elfldr_probes_share_one_lookup()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var accepting = AcceptAndCloseAsync(listener, stop.Token);
        var calls = 0;
        using var cache = Cache((_, family) =>
        {
            calls++;
            Assert.Equal(AddressFamily.InterNetwork, family);
            return [IPAddress.Loopback];
        });
        var probe = new TcpElfldrProbe(new PS5Options { Host = "ps5.lan", ElfldrPort = port }, cache);

        Assert.True(await probe.IsListeningAsync(CancellationToken.None));
        Assert.True(await probe.IsListeningAsync(CancellationToken.None));
        Assert.Equal(1, calls);

        await stop.CancelAsync();
        listener.Stop();
        await accepting;
    }

    [Fact]
    public async Task Http_connections_share_one_lookup()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var accepting = AcceptAndCloseAsync(listener, stop.Token);
        var calls = 0;
        using var cache = Cache((_, family) =>
        {
            calls++;
            Assert.Equal(AddressFamily.InterNetwork, family);
            return [IPAddress.Loopback];
        });
        var handler = cache.CreateHandler();
        handler.UseProxy = false;
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri($"http://ps5.lan:{port}/"),
            Timeout = TimeSpan.FromSeconds(2),
        };

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.GetAsync("version"));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.GetAsync("version"));
        Assert.Equal(1, calls);

        await stop.CancelAsync();
        listener.Stop();
        await accepting;
    }

    [Fact]
    public async Task Editing_a_console_drops_its_cached_hosts_and_leaves_other_names()
    {
        var calls = 0;
        using var cache = Cache((host, _) => [IPAddress.Parse(host == "stable.lan" ? "192.0.2.9" : $"192.0.2.{++calls}")]);
        var registry = new ConsoleRegistry(new ConsolesOptions(), new FakeConnectorFactory(), TimeProvider.System);
        var invalidator = new ConsoleDnsInvalidator(registry, cache);

        Assert.Equal(IPAddress.Parse("192.0.2.9"), Assert.Single(await cache.ResolveAsync("stable.lan", CancellationToken.None)));
        Assert.Equal(IPAddress.Parse("192.0.2.1"), Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));
        Assert.Equal(IPAddress.Parse("192.0.2.1"), Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));

        var added = registry.Add("ps5", new PS5Options { Host = "ps5.lan", PayloadManagerUrl = "http://manager.lan:8084/" });
        Assert.Equal(ConsoleEditStatus.Ok, added.Status);
        Assert.Equal(IPAddress.Parse("192.0.2.2"), Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));
        Assert.Equal(IPAddress.Parse("192.0.2.3"), Assert.Single(await cache.ResolveAsync("manager.lan", CancellationToken.None)));
        Assert.Equal(IPAddress.Parse("192.0.2.9"), Assert.Single(await cache.ResolveAsync("stable.lan", CancellationToken.None)));

        var updated = registry.Update("ps5", new PS5Options { Host = "other.lan" });
        Assert.Equal(ConsoleEditStatus.Ok, updated.Status);
        Assert.Equal(IPAddress.Parse("192.0.2.4"), Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None)));
        Assert.Equal(IPAddress.Parse("192.0.2.5"), Assert.Single(await cache.ResolveAsync("manager.lan", CancellationToken.None)));
        Assert.Equal(IPAddress.Parse("192.0.2.6"), Assert.Single(await cache.ResolveAsync("other.lan", CancellationToken.None)));
        Assert.Equal(IPAddress.Parse("192.0.2.9"), Assert.Single(await cache.ResolveAsync("stable.lan", CancellationToken.None)));
        Assert.Equal(6, calls);

        await invalidator.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Overlapping_console_and_manager_names_keep_the_configured_records_answers_and_pools()
    {
        var options = new ConsolesOptions();
        options.Consoles["fixed"] = new PS5Options { Host = "fixed.lan", PayloadManagerUrl = "http://manager.lan:8084/" };
        using var registry = new ConsoleRegistry(options, new FakeConnectorFactory(), TimeProvider.System);
        var calls = 0;
        using var cache = Cache((_, _) => [IPAddress.Parse($"192.0.2.{++calls}")]);
        var invalidator = new ConsoleDnsInvalidator(registry, cache);
        var host = await cache.ResolveAsync("fixed.lan", CancellationToken.None);
        var manager = await cache.ResolveAsync("manager.lan", CancellationToken.None);
        var shared = new PS5Options { Host = "manager.lan", PayloadManagerUrl = "http://FIXED.lan:8084/" };

        Assert.True(registry.Add("other", shared).Succeeded);
        Assert.True(registry.Update("other", new PS5Options { Host = "other.lan" }).Succeeded);
        Assert.True(registry.Update("other", shared).Succeeded);
        Assert.True(registry.Remove("other").Succeeded);

        Assert.Equal(0, cache.GenerationFor("fixed.lan"));
        Assert.Equal(0, cache.GenerationFor("manager.lan"));
        Assert.True(cache.GenerationFor("other.lan") > 0);
        Assert.Equal(host, await cache.ResolveAsync("fixed.lan", CancellationToken.None));
        Assert.Equal(manager, await cache.ResolveAsync("manager.lan", CancellationToken.None));
        await invalidator.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task An_edit_retires_sockets_before_the_console_is_visible()
    {
        using var cache = Cache((_, _) => [IPAddress.Loopback]);
        var registry = new ConsoleRegistry(new ConsolesOptions(), new FakeConnectorFactory(), TimeProvider.System);
        var invalidator = new ConsoleDnsInvalidator(registry, cache);
        registry.Changing += _ =>
        {
            Assert.Null(registry.Find("ps5"));
            Assert.Equal(1, cache.HandlerGeneration);
            Assert.Equal(1, cache.GenerationFor("ps5.lan"));
            Assert.Equal(0, cache.GenerationFor("other.lan"));
        };

        var added = registry.Add("ps5", new PS5Options { Host = "ps5.lan" });

        Assert.Equal(ConsoleEditStatus.Ok, added.Status);
        Assert.NotNull(registry.Find("ps5"));
        await invalidator.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Web_setup_keeps_its_own_answer_across_registry_changes()
    {
        await using var server = FtpsrvStandIn.Start();
        var calls = 0;
        using var cache = Cache((_, _) => ++calls == 1 ? [IPAddress.Loopback] : [IPAddress.Parse("127.0.0.2")]);
        var options = new PS5Options { Host = "console.lan", FtpPort = server.Port };
        var harness = new SetupHarness().Services;
        var factory = new SetupSessionFactory(NullLoggerFactory.Instance, harness.Artifacts, TimeProvider.System, cache);
        using var job = factory.Create(options, harness.Ui);
        Assert.NotNull(await job.Services.Files.TryListAsync("/", CancellationToken.None));
        cache.DropDestinations(null, new PS5Options { Host = "other.lan", PayloadManagerUrl = "http://console.lan:8084/" });
        Assert.Equal(IPAddress.Parse("127.0.0.2"), Assert.Single(await cache.ResolveAsync(options.Host, CancellationToken.None)));
        Assert.NotNull(await job.Services.Files.TryListAsync("/", CancellationToken.None));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Testing_a_connection_leaves_the_live_answers_intact()
    {
        var calls = new List<string>();
        using var cache = Cache((host, family) =>
        {
            Assert.Equal(AddressFamily.InterNetwork, family);
            calls.Add(host);
            return [IPAddress.Loopback];
        });
        Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None));
        Assert.Single(await cache.ResolveAsync("mgr.lan", CancellationToken.None));
        calls.Clear();

        var probe = new ConsoleConnectionProbe(new FakeConnectorFactory(), cache);
        var report = await probe.TestAsync(
            new PS5Options { Host = "ps5.lan", PayloadManagerUrl = "http://mgr.lan:8084/" },
            CancellationToken.None);

        Assert.Equal(6, report.Checks.Count);
        Assert.Equal(0, cache.HandlerGeneration);
        Assert.Empty(calls);
        Assert.Single(await cache.ResolveAsync("ps5.lan", CancellationToken.None));
        Assert.Single(await cache.ResolveAsync("mgr.lan", CancellationToken.None));
        Assert.Empty(calls);
    }

    private static ConsoleDnsCache Cache(Func<string, AddressFamily, IPAddress[]> answer) =>
        new(TimeProvider.System, TimeSpan.FromMinutes(5), (host, family, _) => Task.FromResult(answer(host, family)));

    private static async Task AcceptAndCloseAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(cancellationToken);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The listener was stopped.
        }
    }
}
