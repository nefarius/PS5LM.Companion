using System.Net;
using System.Net.Sockets;
using System.Text;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Infrastructure;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Infrastructure;

public sealed class ConsoleConnectionProbeTests
{
    private static readonly ConsoleDnsCache Dns = new(TimeProvider.System, TimeSpan.Zero);

    [Fact]
    public async Task A_reachable_console_passes_except_the_closed_llama_port()
    {
        var connectors = new FakeConnectorFactory();
        var fake = connectors[ConsoleConnectionProbe.ProbeId];
        fake.Payloads.Snapshot = new PayloadCatalogSnapshot(true, true, null, [], new HashSet<string>());
        fake.Elfldr.Listening = true;
        fake.VoidShell.SetUp([]);
        fake.Sensors.Sensors = new ConsoleSensors(40, null, null, null, []);
        var probe = new ConsoleConnectionProbe(connectors, Dns);

        var report = await probe.TestAsync(new PS5Options { Host = "10.0.0.8" }, CancellationToken.None);

        Assert.Equal(
            ["FTP", "Payload Manager", "elfldr", "VoidShell", "ps5-exporter", "llama-server"],
            report.Checks.Select(check => check.Name));
        Assert.Equal(
            [ProbeOutcome.Pass, ProbeOutcome.Pass, ProbeOutcome.Pass, ProbeOutcome.Pass, ProbeOutcome.Pass, ProbeOutcome.Skipped],
            report.Checks.Select(check => check.Outcome));
        Assert.Contains("PS5LM", report.Checks[0].Detail, StringComparison.Ordinal);
        Assert.Contains("Closed until a model is loaded", report.Checks[^1].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unreachable_console_fails_the_checks_that_need_it()
    {
        var connectors = new FakeConnectorFactory();
        connectors[ConsoleConnectionProbe.ProbeId].FileSystem.Unreachable = true;
        var probe = new ConsoleConnectionProbe(connectors, Dns);

        var report = await probe.TestAsync(new PS5Options { Host = "10.0.0.9", VoidShellPort = 0 }, CancellationToken.None);

        Assert.Equal(ProbeOutcome.Fail, report.Checks.Single(check => check.Name == "FTP").Outcome);
        var voidShell = report.Checks.Single(check => check.Name == "VoidShell");
        Assert.Equal(ProbeOutcome.Fail, voidShell.Outcome);
        Assert.Contains("required", voidShell.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            ["FTP", "Payload Manager", "elfldr", "VoidShell", "ps5-exporter", "llama-server"],
            report.Checks.Select(check => check.Name));
        Assert.Equal(ProbeOutcome.Skipped, report.Checks.Single(check => check.Name == "llama-server").Outcome);
        var exporter = report.Checks.Single(check => check.Name == "ps5-exporter");
        Assert.Equal(ProbeOutcome.Skipped, exporter.Outcome);
        Assert.Contains("starts with the PS5LM app", exporter.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_that_cannot_be_addressed_fails_before_any_connection()
    {
        var probe = new ConsoleConnectionProbe(new ThrowingConnectorFactory(), Dns);

        var report = await probe.TestAsync(new PS5Options { Host = "bad host" }, CancellationToken.None);

        var check = Assert.Single(report.Checks);
        Assert.Equal("Settings", check.Name);
        Assert.Equal(ProbeOutcome.Fail, check.Outcome);
    }

    [Fact]
    public async Task A_connection_test_opens_a_new_socket_after_the_status_pool_is_warm()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var accepted = 0;
        var workers = new List<Task>();
        var serving = Task.Run(() => AcceptAsync(listener, () => Interlocked.Increment(ref accepted), stop.Token, workers));
        var cache = new ConsoleDnsCache(TimeProvider.System, TimeSpan.FromMinutes(5), (_, _, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Companion:DataDirectory"] = Path.Combine(Path.GetTempPath(), "ps5lm-tests", Guid.NewGuid().ToString("N")),
            })
            .Build();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddPS5Connectivity(configuration);
        services.AddSingleton(cache);
        foreach (var name in new[]
        {
            ConsoleConnectorFactory.LlamaClient,
            ConsoleConnectorFactory.ExporterClient,
            ConsoleConnectorFactory.PayloadManagerClient,
            ConsoleConnectorFactory.VoidShellHttpClient,
        })
        {
            DisableProxy(services, name);
            DisableProxy(services, name + ConsoleConnectorFactory.FreshSuffix);
        }
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        try
        {
            var pooled = provider.GetRequiredService<IHttpClientFactory>().CreateClient(ConsoleConnectorFactory.LlamaClient);
            pooled.BaseAddress = new Uri($"http://ps5.lan:{port}/");
            pooled.Timeout = TimeSpan.FromSeconds(2);
            Assert.Equal(HttpStatusCode.OK, (await pooled.GetAsync("metrics")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await pooled.GetAsync("metrics")).StatusCode);
            Assert.Equal(1, Volatile.Read(ref accepted));

            await provider.GetRequiredService<IConsoleProbe>().TestAsync(
                new PS5Options
                {
                    Host = "ps5.lan",
                    LlamaPort = port,
                    FtpPort = 1,
                    ExporterPort = 1,
                    ElfldrPort = 1,
                    VoidShellPort = 1,
                    PayloadManagerUrl = "http://ps5.lan:1/",
                },
                CancellationToken.None);

            Assert.True(Volatile.Read(ref accepted) > 1);
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await serving;
            await Task.WhenAll(workers);
        }
    }

    private static void DisableProxy(IServiceCollection services, string name)
    {
        services.Configure<HttpClientFactoryOptions>(name, options =>
        {
            options.HttpMessageHandlerBuilderActions.Add(builder =>
            {
                if (builder.PrimaryHandler is SocketsHttpHandler handler)
                {
                    handler.UseProxy = false;
                }
                else if (builder.PrimaryHandler is RetiringHandler retiring)
                {
                    retiring.UseDirectConnection();
                }
            });
        });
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

                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: keep-alive\r\n\r\n"u8.ToArray(), cancellationToken);
                pending = [.. Encoding.ASCII.GetBytes(text[(end + 4)..])];
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The client or the test closed the socket.
        }
    }

    private sealed class ThrowingConnectorFactory : IConsoleConnectorFactory
    {
        public ConsoleConnectors Create(string consoleId, PS5Options options) =>
            throw new UriFormatException("Invalid host.");
    }
}
