using System.Net;
using System.Net.Sockets;

using Microsoft.AspNetCore.Http;

using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Infrastructure;
using PS5LM.Companion.Infrastructure.Http;
using PS5LM.Companion.Tests.Support;

using Refit;

namespace PS5LM.Companion.Tests.Infrastructure;

public sealed class LlamaServerProbeTests
{
    private sealed class FakeApi : ILlamaServerApi, IPS5ExporterApi
    {
        public Func<IApiResponse<string>>? Metrics { get; set; }

        public Func<IApiResponse<ModelListResponse>>? Models { get; set; }

        public Task<IApiResponse<string>> GetMetricsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Metrics?.Invoke() ?? throw new HttpRequestException("refused", new SocketException()));

        Task<IApiResponse<string>> ILlamaServerApi.GetMetricsAsync(CancellationToken cancellationToken, string? authorization) =>
            GetMetricsAsync(cancellationToken);

        public Task<IApiResponse<ModelListResponse>> GetModelsAsync(CancellationToken cancellationToken, string? authorization) =>
            Task.FromResult(Models?.Invoke() ?? throw new HttpRequestException("refused"));
    }

    private static IApiResponse<T> Response<T>(HttpStatusCode code, T? content) =>
        new ApiResponse<T>(new HttpResponseMessage(code) { RequestMessage = new HttpRequestMessage() }, content, new RefitSettings());

    [Fact]
    public async Task A_refused_connection_is_closed_not_an_error()
    {
        var result = await new LlamaServerProbe(new FakeApi()).ProbeAsync(CancellationToken.None);

        Assert.Equal(LlamaServerState.Closed, result.State);
    }

    [Fact]
    public async Task Serving_metrics_carry_the_time_the_request_was_sent()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero));
        var api = new FakeApi
        {
            Metrics = () =>
            {
                time.Advance(TimeSpan.FromSeconds(2)); // the answer arrives later than the request was sent
                return Response(HttpStatusCode.OK, "tokens_predicted_total 1\n");
            },
            Models = () => Response(HttpStatusCode.OK, new ModelListResponse([new ModelEntry("m.gguf")])),
        };

        var result = await new LlamaServerProbe(api, time).ProbeAsync(CancellationToken.None);

        Assert.Equal(LlamaServerState.Serving, result.State);
        Assert.Equal(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero), result.MetricsObservedAt);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, LlamaServerState.Serving)]
    [InlineData(HttpStatusCode.NotImplemented, LlamaServerState.Serving)]
    [InlineData(HttpStatusCode.InternalServerError, LlamaServerState.Closed)]
    [InlineData(HttpStatusCode.Unauthorized, LlamaServerState.Closed)]
    [InlineData(HttpStatusCode.Forbidden, LlamaServerState.Closed)]
    public async Task Only_a_missing_metrics_route_still_counts_as_serving(HttpStatusCode status, LlamaServerState expected)
    {
        var api = new FakeApi
        {
            Metrics = () => Response<string>(status, null),
            Models = () => Response(HttpStatusCode.OK, new ModelListResponse([new ModelEntry("m.gguf")])),
        };

        var result = await new LlamaServerProbe(api).ProbeAsync(CancellationToken.None);

        Assert.Equal(expected, result.State);
    }

    [Fact]
    public async Task A_503_means_the_model_is_still_loading()
    {
        var api = new FakeApi { Metrics = () => Response<string>(HttpStatusCode.ServiceUnavailable, null) };

        var result = await new LlamaServerProbe(api).ProbeAsync(CancellationToken.None);

        Assert.Equal(LlamaServerState.Loading, result.State);
    }

    [Fact]
    public async Task Metrics_without_llama_counters_are_not_ready_yet()
    {
        var api = new FakeApi { Metrics = () => Response(HttpStatusCode.OK, "unrelated 1") };

        var result = await new LlamaServerProbe(api).ProbeAsync(CancellationToken.None);

        Assert.Equal(LlamaServerState.Loading, result.State);
    }

    [Fact]
    public async Task Serving_returns_the_metrics_and_the_loaded_model()
    {
        var api = new FakeApi
        {
            Metrics = () => Response(HttpStatusCode.OK, FakeLlamaProbe.Metrics(5, 1)),
            Models = () => Response(HttpStatusCode.OK, new ModelListResponse([new ModelEntry("Qwen.gguf")])),
        };

        var result = await new LlamaServerProbe(api).ProbeAsync(CancellationToken.None);

        Assert.Equal(LlamaServerState.Serving, result.State);
        Assert.Equal("Qwen.gguf", result.LoadedModel);
        Assert.Contains("tokens_predicted_total", result.MetricsText);
    }

    [Fact]
    public async Task A_failing_models_endpoint_does_not_break_serving()
    {
        var api = new FakeApi { Metrics = () => Response(HttpStatusCode.OK, FakeLlamaProbe.Metrics(5, 1)) };

        var result = await new LlamaServerProbe(api).ProbeAsync(CancellationToken.None);

        Assert.Equal(LlamaServerState.Serving, result.State);
        Assert.Null(result.LoadedModel);
    }

    [Fact]
    public async Task Successful_keyless_polling_does_not_start_credential_discovery()
    {
        var fake = new FakeApi
        {
            Metrics = () => Response(HttpStatusCode.OK, "llamacpp:tokens_predicted_total 1\n"),
            Models = () => Response(HttpStatusCode.OK, new ModelListResponse([new ModelEntry("m.gguf")])),
        };
        var reads = 0;
        var keys = new ConsoleLlamaApiKey((_, _) =>
        {
            reads++;
            return Task.FromResult<string?>("unexpected");
        }, TimeProvider.System);
        using var dns = new ConsoleDnsCache(TimeProvider.System, TimeSpan.Zero);
        var probe = new LlamaServerProbe(fake, dns: dns, origin: new Uri("http://console.invalid"), keys: keys);

        Assert.Equal("m.gguf", (await probe.ProbeAsync(CancellationToken.None)).LoadedModel);
        Assert.Equal(0, reads);
    }

    [Theory]
    [InlineData("/metrics")]
    [InlineData("/v1/models")]
    public async Task Direct_auth_retry_stays_on_the_challenging_peer_after_dns_changes(string protectedPath)
    {
        await using var server = await FakeUpstream.StartAsync("console");
        var host = IPAddress.Loopback;
        using var dns = new ConsoleDnsCache(TimeProvider.System, TimeSpan.Zero, (_, _, _) => Task.FromResult(new[] { host }));
        var readPeers = new List<IPAddress>();
        var keys = new ConsoleLlamaApiKey((peer, _) =>
        {
            readPeers.Add(peer);
            host = IPAddress.Parse("127.0.0.2");
            return Task.FromResult<string?>("console-secret");
        }, TimeProvider.System);
        server.Handler = async (context, _) =>
        {
            if (context.Request.Path == protectedPath && context.Request.Headers.Authorization != "Bearer console-secret")
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            }
            else if (context.Request.Path == "/metrics")
            {
                await context.Response.WriteAsync("llamacpp:tokens_predicted_total 1\n");
            }
            else
            {
                await context.Response.WriteAsJsonAsync(new { data = new[] { new { id = "m.gguf" } } });
            }
        };

        var origin = new Uri($"http://console.lan:{server.Port}");
        Assert.Equal(IPAddress.Loopback, await LlamaServerProbe.VerifyDirectAsync(dns, origin, "m.gguf", CancellationToken.None, keys));
        Assert.Equal(IPAddress.Loopback, Assert.Single(readPeers));
        Assert.All(server.Requests, request => Assert.Equal($"console.lan:{server.Port}", request.Headers["Host"]));
        Assert.Contains(server.Requests, request => request.Headers.TryGetValue("Authorization", out var value) && value == "Bearer console-secret");
        Assert.Null(await LlamaServerProbe.VerifyDirectAsync(dns, origin, "m.gguf", CancellationToken.None, keys));
        Assert.Equal(IPAddress.Loopback, Assert.Single(readPeers));
    }

    [Fact]
    public async Task An_indirect_401_never_reads_credentials_if_direct_metrics_redirect()
    {
        await using var server = await FakeUpstream.StartAsync("console");
        server.Handler = (context, _) =>
        {
            context.Response.Redirect("/denied");
            return Task.CompletedTask;
        };
        var fake = new FakeApi { Metrics = () => Response<string>(HttpStatusCode.Unauthorized, null) };
        using var dns = new ConsoleDnsCache(TimeProvider.System, TimeSpan.Zero);
        var reads = 0;
        var keys = new ConsoleLlamaApiKey((_, _) =>
        {
            reads++;
            return Task.FromResult<string?>("unexpected");
        }, TimeProvider.System);
        var origin = new Uri($"http://127.0.0.1:{server.Port}");

        var result = await new LlamaServerProbe(fake, dns: dns, origin: origin, keys: keys).ProbeAsync(CancellationToken.None);

        Assert.Equal(LlamaServerState.Closed, result.State);
        Assert.Equal("/metrics", Assert.Single(server.Requests).Path);
        Assert.Equal(0, reads);
        Assert.Null(keys.Get(IPAddress.Loopback));
    }

    [Fact]
    public async Task Exporter_probe_reads_sensors_and_treats_a_missing_exporter_as_absent()
    {
        var present = new FakeApi { Metrics = () => Response(HttpStatusCode.OK, "ps5_temperature_celsius{sensor=\"soc0\"} 64") };

        var sensors = await new ExporterSensorProbe(present).ReadAsync(CancellationToken.None);
        var absent = await new ExporterSensorProbe(new FakeApi()).ReadAsync(CancellationToken.None);

        Assert.Equal(64, sensors?.SocTemperatureC);
        Assert.Null(absent);
    }
}
