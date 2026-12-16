using System.Net;
using System.Text;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Infrastructure;
using PS5LM.Companion.Infrastructure.Http;

using Refit;

namespace PS5LM.Companion.Tests.Infrastructure;

public sealed class PayloadManagerClientTests
{
    [Fact]
    public async Task List_history_and_autoload_agree_on_slots_and_ignore_extra_fields()
    {
        const string list = """
            {"self":{"id":"pldmgr","running_version":"0.6.3"},"items":[
              {"slot":"repo/kstuff-lite@abcdef12","id":"kstuff-lite","name":"kstuff-lite","filename":"kstuff-lite_v1.11.elf","extra":true},
              {"slot":"repo/elfldr@1234abcd","id":"elfldr","name":"elfldr"},
              {"slot":"","id":"ignored"}
            ],"usb":[],"payloads":[]}
            """;
        var handler = new RoutingHandler(path => path switch
        {
            "/list_payloads" => Json(list),
            "/history_list" => Json("""{"history":["/data/pldmgr/payloads/repo/kstuff-lite@abcdef12/kstuff-lite_v1.11.elf"]}"""),
            "/autoload_status" => Json("""{"list":"repo/elfldr@1234abcd, repo/kstuff-lite@abcdef12","outcomes":"sf","state":"done"}"""),
            "/version" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("0.6.3\n") },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var snapshot = await Client(handler).ReadAsync(CancellationToken.None);

        Assert.True(snapshot.Available);
        Assert.Equal("0.6.3", snapshot.ManagerVersion);
        Assert.Equal(["kstuff-lite", "elfldr"], snapshot.Installed.Select(payload => payload.Id).ToArray());
        Assert.Equal(["repo/elfldr@1234abcd", "repo/kstuff-lite@abcdef12"], snapshot.LaunchRecordedSlots.OrderBy(slot => slot, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task Local_slots_without_id_or_name_derive_their_id_from_the_slot()
    {
        const string list = """
            {"items":[
              {"slot":"local/onionhen","kind":"local","filename":"onionhen.elf"},
              {"slot":"local/shadowmountplus","kind":"local","filename":"shadowmountplus.elf"},
              {"slot":"local/voidshell","kind":"local","filename":"voidshell.elf"},
              {"slot":"usb/custom/file","kind":"usb"},
              {"slot":""}
            ]}
            """;
        var handler = new RoutingHandler(path => path switch
        {
            "/list_payloads" => Json(list),
            "/history_list" => Json("""{"history":["/data/pldmgr/payloads/local/voidshell/voidshell.elf"]}"""),
            "/autoload_status" => Json("""{"list":"local/elfldr,!6000,local/onionhen,!25000,local/shadowmountplus","outcomes":"sfs","state":"done"}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var snapshot = await Client(handler).ReadAsync(CancellationToken.None);

        Assert.True(snapshot.Available);
        Assert.Equal(
            [
                new InstalledPayload("onionhen", "local/onionhen", "onionhen"),
                new InstalledPayload("shadowmountplus", "local/shadowmountplus", "shadowmountplus"),
                new InstalledPayload("voidshell", "local/voidshell", "voidshell"),
            ],
            snapshot.Installed);
        Assert.Contains("local/voidshell", snapshot.LaunchRecordedSlots);
        Assert.Contains("local/shadowmountplus", snapshot.LaunchRecordedSlots);
        Assert.DoesNotContain("local/onionhen", snapshot.LaunchRecordedSlots);
    }

    [Fact]
    public async Task The_version_snapshot_keeps_only_the_parsed_prefix()
    {
        var handler = new RoutingHandler(path => path switch
        {
            "/list_payloads" => Json("""{"items":[]}"""),
            "/version" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("0.6.3 not part of the version") },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var snapshot = await Client(handler).ReadAsync(CancellationToken.None);

        Assert.True(snapshot.Available);
        Assert.Equal("0.6.3", snapshot.ManagerVersion);
    }

    [Fact]
    public async Task The_process_list_feeds_running_names_and_a_failed_list_leaves_them_unknown()
    {
        string Respond(string path, bool processes) => path switch
        {
            "/list_payloads" => """{"items":[]}""",
            "/processes_list" when processes => """{"processes":[{"pid":94,"name":"kstuff.elf","memory":1.5,"is_daemon":true},{"pid":1,"name":""}]}""",
            _ => string.Empty,
        };

        var good = await Client(new RoutingHandler(path => Respond(path, true) is { Length: > 0 } body ? Json(body) : new HttpResponseMessage(HttpStatusCode.NotFound))).ReadAsync(CancellationToken.None);
        var bad = await Client(new RoutingHandler(path => Respond(path, false) is { Length: > 0 } body ? Json(body) : new HttpResponseMessage(HttpStatusCode.NotFound))).ReadAsync(CancellationToken.None);

        Assert.Equal(["kstuff.elf"], good.RunningProcesses!.ToArray());
        Assert.Contains("KSTUFF.ELF", good.RunningProcesses!, StringComparer.OrdinalIgnoreCase);
        Assert.True(bad.Available);
        Assert.Null(bad.RunningProcesses);
    }

    [Fact]
    public async Task A_refused_list_is_an_unavailable_manager()
    {
        var handler = new RoutingHandler(_ => throw new HttpRequestException("refused"));

        var snapshot = await Client(handler).ReadAsync(CancellationToken.None);

        Assert.False(snapshot.Available);
        Assert.Contains("did not answer", snapshot.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_list_that_fails_with_a_500_reports_the_status_and_the_managers_own_text()
    {
        var handler = new RoutingHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("cannot read /data/pldmgr/payloads/repo/x\nbad json", Encoding.UTF8, "text/plain"),
        });

        var snapshot = await Client(handler).ReadAsync(CancellationToken.None);

        Assert.False(snapshot.Available);
        Assert.Contains("running but returned HTTP 500: cannot read /data/pldmgr/payloads/repo/x bad json", snapshot.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_manager_that_never_answers_fails_the_read_instead_of_waiting_forever()
    {
        var handler = new HangingHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://pld.test"), Timeout = TimeSpan.FromMilliseconds(100) };

        var snapshot = await Client(http).ReadAsync(CancellationToken.None);

        Assert.False(snapshot.Available);
        Assert.Contains("did not answer", snapshot.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Caller_cancellation_still_propagates()
    {
        var http = new HttpClient(new HangingHandler()) { BaseAddress = new Uri("http://pld.test"), Timeout = Timeout.InfiniteTimeSpan };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(http).ReadAsync(cts.Token));
    }

    [Theory]
    [InlineData("repo/elfldr@1234abcd", "loadpayload:repo/elfldr%401234abcd")]
    [InlineData("local/onionhen", "loadpayload:local/onionhen")]
    [InlineData("elfldr", "loadpayload:elfldr")]
    public async Task Launch_encodes_the_slot_and_sends_the_manager_header(string slot, string expectedPath)
    {
        HttpRequestMessage? seen = null;
        var handler = new RoutingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("OK", Encoding.UTF8, "text/plain"),
        })
        {
            Capture = request => seen = request,
        };

        var result = await Client(handler).LaunchAsync(slot, CancellationToken.None);

        Assert.True(result.Accepted);
        Assert.NotNull(seen);
        Assert.Equal(HttpMethod.Post, seen!.Method);
        Assert.Contains(expectedPath, seen.RequestUri!.OriginalString, StringComparison.Ordinal);
        Assert.Equal("1", seen.Headers.GetValues("X-PLDMGR-Request").Single());
    }

    [Fact]
    public async Task A_launch_that_never_reached_the_manager_reports_the_transport_error()
    {
        var handler = new RoutingHandler(_ => throw new HttpRequestException("connection refused by test"));

        var result = await Client(handler).LaunchAsync("repo/elfldr@1234abcd", CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Contains("connection refused by test", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_launch_keeps_the_manager_status_and_body()
    {
        var handler = new RoutingHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("Failed to launch payload"),
        });

        var result = await Client(handler).LaunchAsync("repo/etahen@abc", CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal(500, result.StatusCode);
        Assert.Contains("Failed to launch payload", result.Message, StringComparison.Ordinal);
    }

    private static PayloadManagerClient Client(HttpMessageHandler handler) =>
        Client(new HttpClient(handler) { BaseAddress = new Uri("http://pld.test") });

    private static PayloadManagerClient Client(HttpClient http) =>
        new(RestService.For<IPayloadManagerApi>(http));

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class RoutingHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public Action<HttpRequestMessage>? Capture { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Capture?.Invoke(request);
            var response = respond(request.RequestUri!.AbsolutePath);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }
}
