using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Infrastructure.Http;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.App;

public sealed class InferenceGatewayTests
{
    private const string LoadedPath = "/data/PS5LM/models/qwen.gguf";

    /// <summary>The app wired to fake consoles whose llama-servers are real local listeners.</summary>
    private sealed class Cluster : IAsyncDisposable
    {
        public required CompanionFactory Factory { get; init; }

        public required Dictionary<string, FakeUpstream> Upstreams { get; init; }

        public static async Task<Cluster> StartAsync(
            string[] ids,
            IReadOnlyDictionary<string, string>? settings = null,
            string? token = null,
            Func<string, string>? loaded = null,
            bool pools = true)
        {
            var upstreams = new Dictionary<string, FakeUpstream>();
            foreach (var id in ids)
            {
                upstreams[id] = await FakeUpstream.StartAsync(id);
            }

            var configuration = new Dictionary<string, string> { ["Inference:QueueTimeoutSeconds"] = "5" };
            if (pools)
            {
                configuration["Inference:Pools:chat:Model"] = "qwen.gguf";
                for (var i = 0; i < ids.Length; i++)
                {
                    configuration[$"Inference:Pools:chat:Consoles:{i}"] = ids[i];
                }
            }

            foreach (var (key, value) in settings ?? new Dictionary<string, string>())
            {
                configuration[key] = value;
            }

            var factory = new CompanionFactory
            {
                ConsoleIds = ids,
                AccessToken = token,
                LlamaPorts = upstreams.ToDictionary(u => u.Key, u => u.Value.Port),
                Settings = configuration,
            };
            foreach (var id in ids)
            {
                factory.Connectors[id].Llama.Result = new LlamaProbeResult(LlamaServerState.Serving, FakeLlamaProbe.Metrics(10, 1), (loaded ?? (_ => LoadedPath))(id));
            }

            var cluster = new Cluster { Factory = factory, Upstreams = upstreams };
            await cluster.PublishAsync();
            return cluster;
        }

        public async Task PublishAsync()
        {
            foreach (var console in Factory.Registry.All)
            {
                console.Store.Publish(await console.Status.RefreshAsync(CancellationToken.None));
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Factory.DisposeAsync();
            foreach (var upstream in Upstreams.Values)
            {
                await upstream.DisposeAsync();
            }
        }
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static int Total(Cluster cluster) => cluster.Upstreams.Values.Sum(u => u.Requests.Count);

    [Fact]
    public async Task A_verified_ip_keeps_the_configured_virtual_host()
    {
        await using var cluster = await Cluster.StartAsync(["a"],
            new Dictionary<string, string> { ["PS5:Consoles:a:Host"] = "named.invalid" });
        var llama = cluster.Factory.Connectors["a"].Llama;
        llama.Result = llama.Result with { PeerAddress = "127.0.0.1" };
        await cluster.PublishAsync();
        using var client = cluster.Factory.CreateClient();
        using var response = await client.PostAsync("/v1/chat/completions", Json("""{"model":"chat","messages":[]}"""));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var server = cluster.Upstreams["a"];
        Assert.Equal($"named.invalid:{server.Port}", Assert.Single(server.Requests).Headers["Host"]);
    }

    [Fact]
    public async Task A_chat_request_is_forwarded_byte_for_byte_and_answered_by_the_console()
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        using var client = cluster.Factory.CreateClient();
        const string body = """{"model":"chat","messages":[{"role":"user","content":"hi"}],"temperature":0.0}""";

        using var response = await client.PostAsync("/v1/chat/completions?x=1", Json(body));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("a", response.Headers.GetValues("X-PS5LM-Console").Single());
        Assert.Equal("a", response.Headers.GetValues("X-Upstream").Single());
        var received = Assert.Single(cluster.Upstreams["a"].Requests);
        Assert.Equal("POST", received.Method);
        Assert.Equal("/v1/chat/completions", received.Path);
        Assert.Equal("?x=1", received.Query);
        Assert.Equal(body, received.Body);
        Assert.Equal("a", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("upstream").GetString());
    }

    [Fact]
    public async Task An_alternate_name_reaches_the_pool_and_stays_out_of_the_model_list()
    {
        await using var cluster = await Cluster.StartAsync(["a"], new Dictionary<string, string> { ["Inference:Pools:chat:AlternateNames:0"] = "claude-*" });
        using var client = cluster.Factory.CreateClient();

        using var response = await client.PostAsync("/v1/chat/completions", Json("""{"model":"claude-sonnet-4-5","messages":[]}"""));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("chat", response.Headers.GetValues("X-PS5LM-Pool").Single());
        var models = await client.GetFromJsonAsync<JsonElement>("/v1/models");
        Assert.Equal("chat", Assert.Single(models.GetProperty("data").EnumerateArray()).GetProperty("id").GetString());
    }

    [Theory]
    [InlineData("/v1/completions")]
    [InlineData("/v1/responses")]
    [InlineData("/v1/messages")]
    [InlineData("/v1/systemone")]
    [InlineData("/v1/chat/completions/input_tokens")]
    [InlineData("/v1/responses/input_tokens")]
    [InlineData("/v1/messages/count_tokens")]
    public async Task Every_inference_route_is_forwarded(string path)
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        using var client = cluster.Factory.CreateClient();

        using var response = await client.PostAsync(path, Json("""{"model":"chat"}"""));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(path, cluster.Upstreams["a"].Requests.Single().Path);
    }

    [Theory]
    [InlineData("/props")]
    [InlineData("/slots")]
    [InlineData("/v1/embeddings")]
    [InlineData("/v1/chat/completions/control")]
    [InlineData("/models/load")]
    public async Task Admin_and_unsupported_routes_are_not_forwarded(string path)
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        using var client = cluster.Factory.CreateClient();

        using var post = await client.PostAsync(path, Json("""{"model":"chat"}"""));
        using var get = await client.GetAsync(path);

        Assert.NotEqual(HttpStatusCode.OK, post.StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal(0, Total(cluster));
    }

    [Fact]
    public async Task Requests_never_reach_a_console_that_has_another_model_loaded()
    {
        await using var cluster = await Cluster.StartAsync(["a", "b", "c"], loaded: id => id == "b" ? "/data/PS5LM/models/llama.gguf" : LoadedPath);
        using var client = cluster.Factory.CreateClient();

        for (var i = 0; i < 6; i++)
        {
            using var response = await client.PostAsync("/v1/chat/completions", Json("""{"model":"chat"}"""));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Empty(cluster.Upstreams["b"].Requests);
        Assert.Equal(3, cluster.Upstreams["a"].Requests.Count);
        Assert.Equal(3, cluster.Upstreams["c"].Requests.Count);
    }

    [Fact]
    public async Task Concurrent_requests_spread_over_the_consoles()
    {
        await using var cluster = await Cluster.StartAsync(["a", "b"]);
        var release = new TaskCompletionSource();
        foreach (var upstream in cluster.Upstreams.Values)
        {
            upstream.Handler = async (context, _) =>
            {
                await release.Task;
                await context.Response.WriteAsJsonAsync(new { ok = true });
            };
        }

        using var client = cluster.Factory.CreateClient();
        var first = client.PostAsync("/v1/chat/completions", Json("""{"model":"chat"}"""));
        var second = client.PostAsync("/v1/chat/completions", Json("""{"model":"chat"}"""));
        await WaitUntilAsync(() => Total(cluster) == 2);
        release.SetResult();

        using var one = await first;
        using var two = await second;
        Assert.Single(cluster.Upstreams["a"].Requests);
        Assert.Single(cluster.Upstreams["b"].Requests);
        Assert.NotEqual(one.Headers.GetValues("X-PS5LM-Console").Single(), two.Headers.GetValues("X-PS5LM-Console").Single());
    }

    private const string Conversation = """{"model":"chat","messages":[{"role":"system","content":"s"},{"role":"user","content":"first"}]}""";

    [Fact]
    public async Task Turns_of_one_conversation_stay_on_one_console()
    {
        await using var cluster = await Cluster.StartAsync(["a", "b"]);
        using var client = cluster.Factory.CreateClient();

        using var one = await client.PostAsync("/v1/chat/completions", Json(Conversation));
        // Later turns carry more history but the same start.
        using var two = await client.PostAsync("/v1/chat/completions", Json("""{"model":"chat","messages":[{"role":"system","content":"s"},{"role":"user","content":"first"},{"role":"assistant","content":"x"},{"role":"user","content":"more"}]}"""));
        using var three = await client.PostAsync("/v1/chat/completions", Json("""{"model":"chat","messages":[{"role":"system","content":"s"},{"role":"user","content":"other chat"}]}"""));

        Assert.Equal("new", one.Headers.GetValues("X-PS5LM-Affinity").Single());
        Assert.Equal("hit", two.Headers.GetValues("X-PS5LM-Affinity").Single());
        Assert.Equal(one.Headers.GetValues("X-PS5LM-Console").Single(), two.Headers.GetValues("X-PS5LM-Console").Single());
        Assert.Equal("new", three.Headers.GetValues("X-PS5LM-Affinity").Single());
        Assert.NotEqual(one.Headers.GetValues("X-PS5LM-Console").Single(), three.Headers.GetValues("X-PS5LM-Console").Single());
    }

    [Fact]
    public async Task The_session_header_and_cache_key_take_precedence_over_the_conversation_hash()
    {
        await using var cluster = await Cluster.StartAsync(["a", "b"]);
        using var client = cluster.Factory.CreateClient();

        using var first = await client.PostAsync("/v1/chat/completions", Json("""{"model":"chat","prompt_cache_key":"k1","messages":[{"role":"user","content":"x"}]}"""));
        using var second = await client.PostAsync("/v1/chat/completions", Json("""{"model":"chat","prompt_cache_key":"k1","messages":[{"role":"user","content":"completely different"}]}"""));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = Json(Conversation) };
        request.Headers.Add("X-PS5LM-Session", "mine");
        using var third = await client.SendAsync(request);

        Assert.Equal("hit", second.Headers.GetValues("X-PS5LM-Affinity").Single());
        Assert.Equal(first.Headers.GetValues("X-PS5LM-Console").Single(), second.Headers.GetValues("X-PS5LM-Console").Single());
        Assert.Equal("new", third.Headers.GetValues("X-PS5LM-Affinity").Single());
    }

    [Theory]
    [InlineData("/v1/messages/count_tokens")]
    [InlineData("/v1/responses/input_tokens")]
    public async Task Counting_tokens_neither_uses_nor_changes_the_remembered_console(string path)
    {
        await using var cluster = await Cluster.StartAsync(["a", "b"]);
        using var client = cluster.Factory.CreateClient();

        using var turn = await client.PostAsync("/v1/chat/completions", Json(Conversation));
        using var count = await client.PostAsync(path, Json(Conversation));
        using var next = await client.PostAsync("/v1/chat/completions", Json(Conversation));

        Assert.False(count.Headers.Contains("X-PS5LM-Affinity"));
        Assert.Equal("hit", next.Headers.GetValues("X-PS5LM-Affinity").Single());
        Assert.Equal(turn.Headers.GetValues("X-PS5LM-Console").Single(), next.Headers.GetValues("X-PS5LM-Console").Single());
    }

    [Fact]
    public async Task A_request_without_a_conversation_carries_no_affinity_header()
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        using var client = cluster.Factory.CreateClient();

        using var response = await client.PostAsync("/v1/completions", Json("""{"model":"chat","prompt":"hi"}"""));

        Assert.False(response.Headers.Contains("X-PS5LM-Affinity"));
    }

    [Fact]
    public async Task A_busy_console_makes_the_next_request_wait_for_its_slot()
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        var release = new TaskCompletionSource();
        cluster.Upstreams["a"].Handler = async (context, _) =>
        {
            await release.Task;
            await context.Response.WriteAsJsonAsync(new { ok = true });
        };
        using var client = cluster.Factory.CreateClient();

        var first = client.PostAsync("/v1/chat/completions", Json("""{"model":"chat"}"""));
        await WaitUntilAsync(() => Total(cluster) == 1);
        var second = client.PostAsync("/v1/chat/completions", Json("""{"model":"chat"}"""));
        await Task.Delay(200);
        Assert.Equal(1, Total(cluster));
        release.SetResult();

        using var one = await first;
        using var two = await second;
        Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        Assert.Equal(HttpStatusCode.OK, two.StatusCode);
        Assert.Equal(2, Total(cluster));
    }

    [Fact]
    public async Task Server_sent_events_are_streamed_not_buffered()
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        var second = new TaskCompletionSource();
        cluster.Upstreams["a"].Handler = async (context, _) =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("data: one\n\n");
            await context.Response.Body.FlushAsync();
            await second.Task;
            await context.Response.WriteAsync("data: two\n\n");
        };
        using var client = cluster.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = Json("""{"model":"chat","stream":true}""") };

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var firstEvent = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
        second.SetResult();
        await reader.ReadLineAsync(); // blank line
        var secondEvent = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("data: one", firstEvent);
        Assert.Equal("data: two", secondEvent);
    }

    [Fact]
    public async Task Upstream_status_and_body_pass_through()
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        cluster.Upstreams["a"].Handler = async (context, _) =>
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("""{"error":"upstream says no"}""");
        };
        using var client = cluster.Factory.CreateClient();

        using var response = await client.PostAsync("/v1/chat/completions", Json("""{"model":"chat"}"""));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("""{"error":"upstream says no"}""", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_console_that_is_down_gives_a_json_bad_gateway_and_frees_its_slot()
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        await cluster.Upstreams["a"].DisposeAsync(); // the port is now closed, but the status still says Ready
        using var client = cluster.Factory.CreateClient();

        using var first = await client.PostAsync("/v1/chat/completions", Json("""{"model":"chat"}"""));
        using var second = await client.PostAsync("/v1/chat/completions", Json("""{"model":"chat"}"""));

        Assert.Equal(HttpStatusCode.BadGateway, first.StatusCode);
        Assert.Equal("api_error", (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("type").GetString());
        Assert.Equal(HttpStatusCode.BadGateway, second.StatusCode); // not stuck in the queue
    }

    [Fact]
    public async Task A_client_that_disconnects_cancels_the_upstream_request_and_frees_the_slot()
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        var upstreamCancelled = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        cluster.Upstreams["a"].Handler = async (context, _) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                upstreamCancelled.TrySetResult();
            }
        };
        using var client = cluster.Factory.CreateClient();
        using var cts = new CancellationTokenSource();

        var pending = client.PostAsync("/v1/chat/completions", Json("""{"model":"chat"}"""), cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await upstreamCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));

        cluster.Upstreams["a"].Handler = null;
        await WaitUntilAsync(async () =>
        {
            var pools = await client.GetFromJsonAsync<JsonElement>("/api/inference/pools");
            return pools.GetProperty("pools")[0].GetProperty("replicas")[0].GetProperty("activeRequests").GetInt32() == 0;
        });
        using var next = await client.PostAsync("/v1/chat/completions", Json("""{"model":"chat"}"""));
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }

    [Fact]
    public async Task Unknown_models_and_missing_replicas_are_api_style_errors()
    {
        await using var cluster = await Cluster.StartAsync(["a"], loaded: _ => "/data/PS5LM/models/other.gguf");
        using var client = cluster.Factory.CreateClient();

        using var unknown = await client.PostAsync("/v1/chat/completions", Json("""{"model":"ghost"}"""));
        using var none = await client.PostAsync("/v1/chat/completions", Json("""{"model":"chat"}"""));
        using var anthropic = await client.PostAsync("/v1/messages", Json("""{"model":"ghost"}"""));

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("model_not_found", (await unknown.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, none.StatusCode);
        Assert.True(none.Headers.Contains("Retry-After"));
        var shape = await anthropic.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("error", shape.GetProperty("type").GetString());
        Assert.Equal(0, Total(cluster));
    }

    [Fact]
    public async Task A_request_without_a_model_uses_the_only_pool_but_is_rejected_when_there_are_several()
    {
        await using var single = await Cluster.StartAsync(["a"]);
        using var singleClient = single.Factory.CreateClient();
        await using var several = await Cluster.StartAsync(["a"], new Dictionary<string, string>
        {
            ["Inference:Pools:other:Model"] = "other.gguf",
            ["Inference:Pools:other:Consoles:0"] = "a",
        });
        using var severalClient = several.Factory.CreateClient();

        using var accepted = await singleClient.PostAsync("/v1/systemone", Json("""{"state":"x","questions":{}}"""));
        using var rejected = await severalClient.PostAsync("/v1/systemone", Json("""{"state":"x","questions":{}}"""));

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(0, Total(several));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("""{"model":5}""")]
    [InlineData("""{"model":" "}""")]
    public async Task Malformed_bodies_are_rejected_before_any_console_is_chosen(string body)
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        using var client = cluster.Factory.CreateClient();

        using var response = await client.PostAsync("/v1/chat/completions", Json(body));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, Total(cluster));
    }

    [Fact]
    public async Task An_oversized_body_is_rejected()
    {
        await using var cluster = await Cluster.StartAsync(["a"], new Dictionary<string, string> { ["Inference:MaxRequestBodyMegabytes"] = "1" });
        using var client = cluster.Factory.CreateClient();
        var body = $$"""{"model":"chat","pad":"{{new string('x', 2 * 1024 * 1024)}}"}""";

        using var response = await client.PostAsync("/v1/chat/completions", Json(body));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(0, Total(cluster));
    }

    [Fact]
    public async Task The_access_token_is_required_in_either_style_and_never_reaches_the_console()
    {
        await using var cluster = await Cluster.StartAsync(["a"], token: "s3cret");
        using var client = cluster.Factory.CreateClient();

        using var anonymous = await client.PostAsync("/v1/chat/completions", Json("""{"model":"chat"}"""));
        using var wrong = new HttpRequestMessage(HttpMethod.Post, "/v1/messages") { Content = Json("""{"model":"chat"}""") };
        wrong.Headers.Add("x-api-key", "nope");
        using var wrongResponse = await client.SendAsync(wrong);
        using var bearer = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = Json("""{"model":"chat"}""") };
        bearer.Headers.Authorization = new("Bearer", "s3cret");
        using var bearerResponse = await client.SendAsync(bearer);
        using var anthropic = new HttpRequestMessage(HttpMethod.Post, "/v1/messages") { Content = Json("""{"model":"chat"}""") };
        anthropic.Headers.Add("x-api-key", "s3cret");
        anthropic.Headers.Add("anthropic-version", "2023-06-01");
        using var anthropicResponse = await client.SendAsync(anthropic);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("invalid_api_key", (await anonymous.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, wrongResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, bearerResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, anthropicResponse.StatusCode);
        Assert.Equal(2, cluster.Upstreams["a"].Requests.Count);
        foreach (var request in cluster.Upstreams["a"].Requests)
        {
            Assert.DoesNotContain("Authorization", request.Headers.Keys);
            Assert.DoesNotContain("x-api-key", request.Headers.Keys);
            Assert.DoesNotContain("s3cret", string.Join(' ', request.Headers.Values), StringComparison.Ordinal);
        }

        Assert.Contains("anthropic-version", cluster.Upstreams["a"].Requests.Last().Headers.Keys);
    }

    [Fact]
    public async Task Anthropic_routes_get_anthropic_errors_whatever_the_path_case()
    {
        await using var cluster = await Cluster.StartAsync(["a"], token: "s3cret");
        using var client = cluster.Factory.CreateClient();

        using var unauthorized = await client.PostAsync("/V1/Messages", Json("""{"model":"chat"}"""));
        using var unknown = new HttpRequestMessage(HttpMethod.Post, "/V1/messages") { Content = Json("""{"model":"ghost"}""") };
        unknown.Headers.Add("x-api-key", "s3cret");
        using var unknownResponse = await client.SendAsync(unknown);

        var denied = await unauthorized.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Equal("error", denied.GetProperty("type").GetString());
        Assert.Equal("authentication_error", denied.GetProperty("error").GetProperty("type").GetString());
        var missing = await unknownResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.NotFound, unknownResponse.StatusCode);
        Assert.Equal("error", missing.GetProperty("type").GetString());
        Assert.Equal("not_found_error", missing.GetProperty("error").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Proxy_credentials_and_the_session_header_never_reach_the_console()
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        using var client = cluster.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = Json("""{"model":"chat"}""") };
        request.Headers.TryAddWithoutValidation("Proxy-Authorization", "Basic abc");
        request.Headers.Add("X-PS5LM-Session", "conversation-1");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var received = Assert.Single(cluster.Upstreams["a"].Requests);
        Assert.DoesNotContain(received.Headers.Keys, key => key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(received.Headers.Keys, key => key.Equals("X-PS5LM-Session", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("http://attacker.example", null)]
    [InlineData("null", null)]
    [InlineData("http://localhost:81", "same-site")]
    [InlineData(null, "cross-site")]
    [InlineData("http://localhost", "cross-site")]
    public async Task Cross_origin_or_cross_site_browser_requests_are_rejected_even_without_a_companion_token(string? origin, string? site)
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        using var client = cluster.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = Json("""{"model":"chat"}""") };
        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        if (site is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", site);
        }

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(cluster.Upstreams["a"].Requests);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Theory]
    [InlineData("/v1/chat/completions")]
    [InlineData("/api/inference/pools/chat/test")]
    public async Task Anonymous_inference_requires_an_expected_host_even_when_origin_matches(string path)
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        using var client = cluster.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = Json("""{"model":"chat"}""") };
        request.Headers.Host = "public.example";
        request.Headers.Add("Origin", "http://public.example");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(cluster.Upstreams["a"].Requests);
    }

    [Theory]
    [InlineData("public.example", "public.example:8443", "http://public.example:8443", HttpStatusCode.OK)]
    [InlineData("*.public.example", "chat.public.example:8443", "http://chat.public.example:8443", HttpStatusCode.OK)]
    [InlineData("*.public.example", "chat.public.example:8443", "http://chat.public.example", HttpStatusCode.Forbidden)]
    [InlineData("*;*.public.example", "public.example", "http://public.example", HttpStatusCode.Forbidden)]
    [InlineData("*;*.public.example", "notpublic.example", "http://notpublic.example", HttpStatusCode.Forbidden)]
    [InlineData("0.0.0.0;[::]", "public.example", "http://public.example", HttpStatusCode.Forbidden)]
    public async Task Anonymous_inference_honors_scoped_host_patterns_and_still_requires_same_origin(
        string allowedHosts, string host, string origin, HttpStatusCode expected)
    {
        await using var cluster = await Cluster.StartAsync(["a"], new Dictionary<string, string> { ["AllowedHosts"] = allowedHosts });
        using var client = cluster.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = Json("""{"model":"chat"}""") };
        request.Headers.Host = host;
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");

        using var response = await client.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.OK ? 1 : 0, cluster.Upstreams["a"].Requests.Count);
    }

    [Theory]
    [InlineData("test")]
    [InlineData("benchmark")]
    public async Task Cross_site_browsers_cannot_trigger_authenticating_self_tests(string action)
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        using var client = cluster.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/inference/pools/chat/{action}");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(cluster.Upstreams["a"].Requests);
    }

    [Fact]
    public async Task Gateway_sends_only_the_console_key_and_does_not_retry_but_self_test_can_refresh_it()
    {
        await using var server = await FakeUpstream.StartAsync("console");
        var stored = "old-console-key";
        var reads = 0;
        var keys = new ConsoleLlamaApiKey((_, _) =>
        {
            reads++;
            return Task.FromResult<string?>(stored);
        }, TimeProvider.System);
        await keys.RefreshAfterUnauthorizedAsync(IPAddress.Loopback, null, CancellationToken.None);
        stored = "new-console-key";
        server.Handler = async (context, _) =>
        {
            if (context.Request.Headers.Authorization != "Bearer new-console-key")
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsync("Unauthorized");
                return;
            }

            await context.Response.WriteAsJsonAsync(new { choices = new[] { new { message = new { content = "new-console-key accepted" } } } });
        };
        await using var factory = new CompanionFactory
        {
            ConsoleIds = ["a"],
            AccessToken = "companion-key",
            LlamaPorts = new Dictionary<string, int> { ["a"] = server.Port },
            Settings = new Dictionary<string, string>
            {
                ["Inference:Pools:chat:Model"] = "qwen.gguf",
                ["Inference:Pools:chat:Consoles:0"] = "a",
            },
        };
        factory.Connectors["a"].Llama.Result = new LlamaProbeResult(LlamaServerState.Serving, FakeLlamaProbe.Metrics(10, 1), LoadedPath)
        {
            PeerAddress = "127.0.0.1",
        };
        await using var keyed = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IConsoleConnectorFactory>();
            services.AddSingleton<IConsoleConnectorFactory>(new KeyedConnectors(factory.Connectors, keys));
        }));
        using var client = keyed.CreateClient();
        foreach (var console in keyed.Services.GetRequiredService<IConsoleRegistry>().All)
        {
            console.Store.Publish(await console.Status.RefreshAsync(CancellationToken.None));
        }

        client.DefaultRequestHeaders.Authorization = new("Bearer", "companion-key");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = Json("""{"model":"chat"}""") };
        request.Headers.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        request.Headers.Add("Sec-Fetch-Mode", "cors");
        request.Headers.Add("Sec-Fetch-Dest", "empty");
        request.Headers.Add("Sec-Fetch-User", "?1");
        request.Headers.Add("x-api-key", "client-key");
        request.Headers.Add("Cookie", "session=client-cookie");
        using var rejected = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Equal(1, reads);
        var forwarded = Assert.Single(server.Requests);
        Assert.Equal("Bearer old-console-key", forwarded.Headers["Authorization"]);
        Assert.DoesNotContain(forwarded.Headers.Keys, header => header.StartsWith("Sec-Fetch-", StringComparison.OrdinalIgnoreCase));
        Assert.False(forwarded.Headers.ContainsKey("Origin"));
        Assert.False(forwarded.Headers.ContainsKey("x-api-key"));
        Assert.False(forwarded.Headers.ContainsKey("Cookie"));

        using var test = await client.PostAsync("/api/inference/pools/chat/test", null);
        var result = await test.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.OK, test.StatusCode);
        Assert.True(result.GetProperty("passed").GetBoolean());
        Assert.Equal("[removed] accepted", result.GetProperty("consoles")[0].GetProperty("reply").GetString());
        Assert.Equal(2, reads);
        Assert.Equal(3, server.Requests.Count);
        Assert.Equal("Bearer new-console-key", server.Requests.Last().Headers["Authorization"]);
    }

    private sealed class KeyedConnectors(IConsoleConnectorFactory inner, ILlamaApiKeySource keys) : IConsoleConnectorFactory
    {
        public ConsoleConnectors Create(string consoleId, PS5Options options) =>
            inner.Create(consoleId, options) with { LlamaApiKey = keys };
    }

    [Fact]
    public async Task The_self_test_asks_for_stream_usage_only_when_it_streams()
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        cluster.Upstreams["a"].Handler = (context, _) =>
        {
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync("""{"choices":[{"message":{"content":"ok"}}],"usage":{"prompt_tokens":3,"completion_tokens":1}}""");
        };
        using var client = cluster.Factory.CreateClient();

        using var check = await client.PostAsync("/api/inference/pools/chat/test", null);

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var body = JsonDocument.Parse(Assert.Single(cluster.Upstreams["a"].Requests).Body).RootElement;
        Assert.False(body.GetProperty("stream").GetBoolean());
        Assert.False(body.TryGetProperty("stream_options", out _));
    }

    [Fact]
    public async Task Models_lists_the_aliases_with_their_ready_replicas()
    {
        await using var cluster = await Cluster.StartAsync(["a", "b"], loaded: id => id == "b" ? "/data/PS5LM/models/llama.gguf" : LoadedPath);
        using var client = cluster.Factory.CreateClient();

        var models = await client.GetFromJsonAsync<JsonElement>("/v1/models");
        var pools = await client.GetFromJsonAsync<JsonElement>("/api/inference/pools");

        var model = models.GetProperty("data").EnumerateArray().Single();
        Assert.Equal("list", models.GetProperty("object").GetString());
        Assert.Equal("chat", model.GetProperty("id").GetString());
        Assert.Equal(2, model.GetProperty("ps5lm").GetProperty("replicas").GetInt32());
        Assert.Equal(1, model.GetProperty("ps5lm").GetProperty("ready").GetInt32());
        Assert.True(pools.GetProperty("enabled").GetBoolean());
        var replicas = pools.GetProperty("pools")[0].GetProperty("replicas").EnumerateArray().ToDictionary(r => r.GetProperty("consoleId").GetString()!);
        Assert.True(replicas["a"].GetProperty("eligible").GetBoolean());
        Assert.False(replicas["b"].GetProperty("eligible").GetBoolean());
        Assert.Contains("llama.gguf", replicas["b"].GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, Total(cluster));
    }

    [Fact]
    public async Task A_pool_added_after_startup_is_served_without_a_restart()
    {
        await using var cluster = await Cluster.StartAsync(["a"], pools: false);
        using var client = cluster.Factory.CreateClient();

        using var before = await client.PostAsync("/v1/chat/completions", Json("""{"model":"chat"}"""));
        var pools = await client.GetFromJsonAsync<JsonElement>("/api/inference/pools");

        Assert.Equal(HttpStatusCode.NotFound, before.StatusCode);
        Assert.Equal("model_not_found", (await before.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("type").GetString());
        Assert.Equal(0, Total(cluster));
        Assert.False(pools.GetProperty("enabled").GetBoolean());
        Assert.Empty(pools.GetProperty("pools").EnumerateArray());

        using var created = await client.PostAsJsonAsync("/api/inference/pools", new { alias = "chat", model = "qwen.gguf", consoles = new[] { "a" } });
        using var after = await client.PostAsync("/v1/chat/completions", Json("""{"model":"chat"}"""));

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal(1, Total(cluster));
    }

    [Fact]
    public async Task The_process_health_check_is_unchanged()
    {
        await using var cluster = await Cluster.StartAsync(["a"], loaded: _ => "/data/PS5LM/models/other.gguf");
        using var client = cluster.Factory.CreateClient();

        using var health = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    private static Task Completion(HttpContext context, string _) =>
        context.Response.WriteAsJsonAsync(new
        {
            choices = new[] { new { message = new { role = "assistant", content = "ok" } } },
            usage = new { prompt_tokens = 12, completion_tokens = 1 },
        });

    private static async Task Stream(HttpContext context, string _)
    {
        context.Response.ContentType = "text/event-stream";
        foreach (var piece in new[] { "The", " sky", " is", " blue" })
        {
            await context.Response.WriteAsync($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{piece}\"}}}}]}}\n\n");
            await context.Response.Body.FlushAsync();
            await Task.Delay(20);
        }

        await context.Response.WriteAsync("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":30,\"completion_tokens\":4},\"timings\":{\"prompt_per_second\":55.5,\"predicted_per_second\":7.25}}\n\n");
        await context.Response.WriteAsync("data: [DONE]\n\n");
    }

    [Fact]
    public async Task The_self_test_checks_every_ready_console_and_skips_the_others()
    {
        await using var cluster = await Cluster.StartAsync(["a", "b", "c"], loaded: id => id == "c" ? "/data/PS5LM/models/llama.gguf" : LoadedPath);
        cluster.Upstreams["a"].Handler = Completion;
        cluster.Upstreams["b"].Handler = async (context, _) =>
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsync("boom");
        };
        using var client = cluster.Factory.CreateClient();

        using var response = await client.PostAsync("/api/inference/pools/chat/test", null);
        var run = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(run.GetProperty("passed").GetBoolean()); // b failed
        var consoles = run.GetProperty("consoles").EnumerateArray().ToDictionary(c => c.GetProperty("consoleId").GetString()!);
        Assert.Equal("Passed", consoles["a"].GetProperty("outcome").GetString());
        Assert.Equal("ok", consoles["a"].GetProperty("reply").GetString());
        Assert.Equal(12, consoles["a"].GetProperty("promptTokens").GetInt32());
        Assert.Equal("Failed", consoles["b"].GetProperty("outcome").GetString());
        Assert.Contains("HTTP 500", consoles["b"].GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal("Skipped", consoles["c"].GetProperty("outcome").GetString());
        Assert.Empty(cluster.Upstreams["c"].Requests);

        var sent = JsonDocument.Parse(cluster.Upstreams["a"].Requests.Single().Body).RootElement;
        Assert.Equal("/v1/chat/completions", cluster.Upstreams["a"].Requests.Single().Path);
        Assert.False(sent.GetProperty("stream").GetBoolean());
        Assert.Equal("0", sent.GetProperty("temperature").GetRawText()); // an integer: old builds stop on 0.0
        Assert.Equal(8, sent.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task The_benchmark_measures_first_token_and_speed_from_the_stream()
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        cluster.Upstreams["a"].Handler = Stream;
        using var client = cluster.Factory.CreateClient();

        using var response = await client.PostAsync("/api/inference/pools/chat/benchmark", null);
        var run = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.True(run.GetProperty("passed").GetBoolean());
        Assert.Equal("Benchmark", run.GetProperty("kind").GetString());
        var console = run.GetProperty("consoles")[0];
        Assert.Equal("The sky is blue", console.GetProperty("reply").GetString());
        Assert.Equal(55.5, console.GetProperty("promptTokensPerSecond").GetDouble());
        Assert.Equal(7.25, console.GetProperty("generationTokensPerSecond").GetDouble());
        Assert.Equal(4, console.GetProperty("completionTokens").GetInt32());
        Assert.InRange(console.GetProperty("timeToFirstTokenMs").GetDouble(), 0, console.GetProperty("totalMs").GetDouble());
        Assert.True(JsonDocument.Parse(cluster.Upstreams["a"].Requests.Single().Body).RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task A_benchmark_stream_cut_off_before_done_fails_even_with_partial_text_and_timings()
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        cluster.Upstreams["a"].Handler = async (context, _) =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"The\"}}]}\n\n");
            await context.Response.WriteAsync("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":30,\"completion_tokens\":1},\"timings\":{\"predicted_per_second\":7.25}}\n\n");
        };
        using var client = cluster.Factory.CreateClient();

        var run = await (await client.PostAsync("/api/inference/pools/chat/benchmark", null)).Content.ReadFromJsonAsync<JsonElement>();

        var console = run.GetProperty("consoles")[0];
        Assert.False(run.GetProperty("passed").GetBoolean());
        Assert.Equal("Failed", console.GetProperty("outcome").GetString());
        Assert.Contains("[DONE]", console.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, console.GetProperty("generationTokensPerSecond").ValueKind);
    }

    [Fact]
    public async Task A_console_with_no_text_in_its_answer_fails_the_check()
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        using var client = cluster.Factory.CreateClient(); // the default fake answers JSON without choices

        var run = await (await client.PostAsync("/api/inference/pools/chat/test", null)).Content.ReadFromJsonAsync<JsonElement>();

        Assert.False(run.GetProperty("passed").GetBoolean());
        Assert.Equal("Failed", run.GetProperty("consoles")[0].GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Completion_tokens_without_any_text_still_fail_the_check()
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        cluster.Upstreams["a"].Handler = (context, _) => context.Response.WriteAsJsonAsync(new
        {
            choices = new[] { new { message = new { role = "assistant", content = "" } } },
            usage = new { prompt_tokens = 12, completion_tokens = 5 },
        });
        using var client = cluster.Factory.CreateClient();

        var run = await (await client.PostAsync("/api/inference/pools/chat/test", null)).Content.ReadFromJsonAsync<JsonElement>();

        var console = run.GetProperty("consoles")[0];
        Assert.False(run.GetProperty("passed").GetBoolean());
        Assert.Equal("Failed", console.GetProperty("outcome").GetString());
        Assert.Equal(5, console.GetProperty("completionTokens").GetInt32());
    }

    [Fact]
    public async Task The_self_test_runs_one_at_a_time_and_keeps_the_last_result()
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        var release = new TaskCompletionSource();
        cluster.Upstreams["a"].Handler = async (context, body) =>
        {
            await release.Task;
            await Completion(context, body);
        };
        using var client = cluster.Factory.CreateClient();

        var first = client.PostAsync("/api/inference/pools/chat/test", null);
        await WaitUntilAsync(() => Total(cluster) == 1);
        using var second = await client.PostAsync("/api/inference/pools/chat/benchmark", null);
        release.SetResult();
        using var firstResponse = await first;
        var results = await client.GetFromJsonAsync<JsonElement>("/api/inference/pools/chat/results");

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.True(results.GetProperty("check").GetProperty("passed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, results.GetProperty("benchmark").ValueKind);
    }

    [Fact]
    public async Task The_self_test_endpoints_reject_unknown_aliases_and_need_the_token()
    {
        await using var cluster = await Cluster.StartAsync(["a"], token: "s3cret");
        using var client = cluster.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "s3cret");
        using var anonymous = cluster.Factory.CreateClient();

        using var ghostTest = await client.PostAsync("/api/inference/pools/ghost/test", null);
        using var ghostResults = await client.GetAsync("/api/inference/pools/ghost/results");
        using var noToken = await anonymous.PostAsync("/api/inference/pools/chat/test", null);

        Assert.Equal(HttpStatusCode.NotFound, ghostTest.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, ghostResults.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        Assert.Equal(0, Total(cluster));
    }

    [Fact]
    public async Task The_inference_page_renders_with_and_without_pools()
    {
        await using var on = await Cluster.StartAsync(["a"]);
        await using var off = await Cluster.StartAsync(["a"], pools: false);
        using var onClient = on.Factory.CreateClient();
        using var offClient = off.Factory.CreateClient();

        var enabled = await onClient.GetStringAsync("/inference");
        var disabled = await offClient.GetStringAsync("/inference");

        Assert.Contains("Benchmark", enabled, StringComparison.Ordinal);
        Assert.Contains("qwen.gguf", enabled, StringComparison.Ordinal);
        Assert.Contains("The gateway is off", disabled, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_inference_page_shows_the_loaded_and_loading_models_during_a_switch()
    {
        await using var cluster = await Cluster.StartAsync(["a"]);
        cluster.Factory.Registry.Find("a")!.Store.Publish(CompanionStatus.Initial with
        {
            Lifecycle = CompanionLifecycle.Ready,
            LoadedModel = "/data/PS5LM/models/a.gguf",
            LoadingModel = "/data/PS5LM/models/b.gguf",
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        using var client = cluster.Factory.CreateClient();

        var html = await client.GetStringAsync("/inference");

        Assert.Contains("/data/PS5LM/models/a.gguf (loading b.gguf)", html, StringComparison.Ordinal);
    }

    private static Task WaitUntilAsync(Func<bool> condition) => WaitUntilAsync(() => Task.FromResult(condition()));

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition was not met in time.");
            await Task.Delay(25);
        }
    }
}
