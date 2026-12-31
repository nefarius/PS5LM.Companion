using System.Net;
using System.Text;

using Microsoft.Extensions.Time.Testing;

using Polly.Timeout;

using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Infrastructure.Http;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Infrastructure;

public sealed class AppControlClientTests
{
    private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond, out StubHandler handler)
    {
        handler = new StubHandler(respond);
        return new HttpClient(handler) { BaseAddress = new Uri("http://ps5:7007/") };
    }

    private static HttpResponseMessage VoidShell(HttpRequestMessage request) => request.RequestUri!.AbsolutePath switch
    {
        "/api/version" => Json("""{"version":"V1.1"}"""),
        "/api/library" => Json("""{"games":[{"id":"PPSA01325","exists":true},{"id":"PPSA99575","exists":true},{"id":"PPSA99581","exists":false}]}"""),
        "/api/stats" => Json("""{"state":"GAME","active_game":"PPSA9957","version":"V1.1"}"""),
        "/api/launch" => Json("""{"status":"ok"}"""),
        _ => new HttpResponseMessage(HttpStatusCode.NotFound),
    };

    [Fact]
    public async Task VoidShell_probe_reads_library_and_foreground_title()
    {
        var snapshot = await new VoidShellClient(Client(VoidShell, out _)).ProbeAsync(CancellationToken.None);

        Assert.True(snapshot.Available);
        Assert.Equal("V1.1", snapshot.Version);
        Assert.Equal(["PPSA01325", "PPSA99575"], snapshot.InstalledTitleIds);
        Assert.True(snapshot.RunningKnown);
        Assert.Equal("PPSA9957", snapshot.ActiveTitleId);
    }

    [Fact]
    public async Task VoidShell_keeps_a_stale_active_game_out_of_the_foreground_when_the_state_is_menu()
    {
        var client = new VoidShellClient(Client(
            r => r.RequestUri!.AbsolutePath == "/api/stats" ? Json("""{"state":"MENU","active_game":"PPSA9957"}""") : VoidShell(r),
            out _));

        var snapshot = await client.ProbeAsync(CancellationToken.None);

        Assert.True(snapshot.RunningKnown);
        Assert.Null(snapshot.ActiveTitleId);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("""{"version":5}""")]
    [InlineData("""{"version":""}""")]
    [InlineData("""{"semver":7}""")]
    public async Task VoidShell_with_unexpected_json_shapes_is_unavailable(string body)
    {
        var snapshot = await new VoidShellClient(Client(_ => Json(body), out _)).ProbeAsync(CancellationToken.None);

        Assert.False(snapshot.Available);
    }

    [Fact]
    public async Task Malformed_library_entries_are_skipped()
    {
        var client = new VoidShellClient(Client(
            r => r.RequestUri!.AbsolutePath == "/api/library" ? Json("""{"games":[1,"x",null,{"id":"PPSA99575"}]}""") : VoidShell(r),
            out _));

        var snapshot = await client.ProbeAsync(CancellationToken.None);

        Assert.Equal(["PPSA99575"], snapshot.InstalledTitleIds);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, """{"games":[]}""")]
    [InlineData(HttpStatusCode.OK, "{")]
    [InlineData(HttpStatusCode.OK, "{}")]
    [InlineData(HttpStatusCode.OK, """{"games":{}}""")]
    public async Task A_library_that_cannot_be_read_is_unavailable(HttpStatusCode code, string body)
    {
        var client = new VoidShellClient(Client(
            r => r.RequestUri!.AbsolutePath == "/api/library" ? Json(body, code) : VoidShell(r),
            out _));

        var snapshot = await client.ProbeAsync(CancellationToken.None);

        Assert.False(snapshot.Available);
        Assert.Contains("library", snapshot.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_empty_library_stays_available()
    {
        var client = new VoidShellClient(Client(
            r => r.RequestUri!.AbsolutePath == "/api/library" ? Json("""{"games":[]}""") : VoidShell(r),
            out _));

        var snapshot = await client.ProbeAsync(CancellationToken.None);

        Assert.True(snapshot.Available);
        Assert.Empty(snapshot.InstalledTitleIds);
    }

    [Fact]
    public async Task VoidShell_launch_posts_the_title_id_as_text()
    {
        Task<string>? posted = null;
        using var launch = Client(request =>
        {
            posted = request.Content!.ReadAsStringAsync();
            return Json("""{"status":"ok"}""");
        }, out var handler);
        launch.BaseAddress = new Uri("http://ps5:7007/prefix/");
        var client = new VoidShellClient(Client(_ => throw new InvalidOperationException(), out _), launch);

        var result = await client.LaunchAsync("PPSA99575", CancellationToken.None);

        Assert.True(result.Accepted);
        Assert.False(result.Confirmed);
        Assert.Equal("PPSA99575", await posted!);
        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/prefix/api/launch?wait=1&timeout_ms=10000", request.RequestUri!.PathAndQuery);
        Assert.Equal("text/plain", request.Content!.Headers.ContentType!.MediaType);
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("{}")]
    [InlineData("""{"status":"error"}""")]
    [InlineData("""{"status":"ok","confirmed":false}""")]
    [InlineData("""{"status":"ok","confirmed":true,"already_running":false,"running_app":"PPSA99581"}""")]
    [InlineData("""{"status":"ok","confirmed":"yes"}""")]
    public async Task Invalid_success_is_not_a_queued_launch(string body)
    {
        var client = new VoidShellClient(Client(_ => Json(body), out var handler));
        var result = await client.LaunchAsync("PPSA99575", CancellationToken.None);
        Assert.True(result.Dispatched);
        Assert.False(result.Accepted);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Oversize_reply_and_transport_timeout_do_not_retry()
    {
        var large = new VoidShellClient(Client(_ => Json(new string(' ', 65536) + """{"status":"ok"}"""), out var handler));
        Assert.False((await large.LaunchAsync("PPSA99575", CancellationToken.None)).Accepted);
        Assert.Single(handler.Requests);

        var client = new VoidShellClient(Client(_ => throw new TaskCanceledException(), out var timed));
        var result = await client.LaunchAsync("PPSA99575", CancellationToken.None);
        Assert.True(result.Dispatched);
        Assert.False(result.Accepted);
        Assert.Single(timed.Requests);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.LaunchAsync("PPSA99575", new CancellationToken(true)));
    }

    [Fact]
    public async Task The_fork_reports_its_semver_next_to_the_unchanged_version_and_upstream_has_none()
    {
        var fork = new VoidShellClient(Client(
            r => r.RequestUri!.AbsolutePath == "/api/stats" ? Json("""{"state":"GAME","active_game":"PPSA9957","version":"V1.1","semver":" 1.1.1-nefarius.4 "}""") : VoidShell(r),
            out _));
        var upstream = new VoidShellClient(Client(VoidShell, out _));
        var malformed = new VoidShellClient(Client(
            r => r.RequestUri!.AbsolutePath == "/api/stats" ? Json("""{"state":"GAME","active_game":"PPSA9957","version":"V1.1","semver":7}""") : VoidShell(r),
            out _));

        var forkSnapshot = await fork.ProbeAsync(CancellationToken.None);
        var upstreamSnapshot = await upstream.ProbeAsync(CancellationToken.None);
        var malformedSnapshot = await malformed.ProbeAsync(CancellationToken.None);

        Assert.Equal("V1.1", forkSnapshot.Version);
        Assert.Equal("1.1.1-nefarius.4", forkSnapshot.SemVer);
        Assert.Null(upstreamSnapshot.SemVer);
        Assert.True(malformedSnapshot.Available);
        Assert.Null(malformedSnapshot.SemVer);
    }

    [Fact]
    public async Task A_version_body_with_only_semver_is_still_VoidShell()
    {
        var client = new VoidShellClient(Client(
            r => r.RequestUri!.AbsolutePath switch
            {
                "/api/stats" => Json("""{"state":"GAME","running_app":"PPSA99575"}"""),
                "/api/version" => Json("""{"semver":"1.2.0"}"""),
                _ => VoidShell(r),
            },
            out var handler));

        var snapshot = await client.ProbeAsync(CancellationToken.None);

        Assert.True(snapshot.Available);
        Assert.Null(snapshot.Version);
        Assert.Equal("1.2.0", snapshot.SemVer);
        Assert.Contains("/api/version", handler.Requests.Select(request => request.RequestUri!.AbsolutePath));
    }

    [Fact]
    public async Task A_stats_body_with_only_semver_is_still_VoidShell()
    {
        var client = new VoidShellClient(Client(
            r => r.RequestUri!.AbsolutePath == "/api/stats" ? Json("""{"state":"GAME","running_app":"PPSA99575","semver":"1.2.0"}""") : VoidShell(r),
            out var handler));

        var snapshot = await client.ProbeAsync(CancellationToken.None);

        Assert.True(snapshot.Available);
        Assert.Null(snapshot.Version);
        Assert.Equal("1.2.0", snapshot.SemVer);
        Assert.DoesNotContain("/api/version", handler.Requests.Select(request => request.RequestUri!.AbsolutePath));
    }

    [Fact]
    public async Task Stats_with_a_version_skips_the_version_endpoint()
    {
        var client = new VoidShellClient(Client(VoidShell, out var handler));

        var snapshot = await client.ProbeAsync(CancellationToken.None);

        Assert.True(snapshot.Available);
        Assert.Equal("V1.1", snapshot.Version);
        Assert.Equal(["/api/stats", "/api/library"], handler.Requests.Select(request => request.RequestUri!.AbsolutePath).ToArray());
    }

    [Fact]
    public async Task Stats_without_a_version_falls_back_to_the_version_endpoint()
    {
        var client = new VoidShellClient(Client(
            r => r.RequestUri!.AbsolutePath == "/api/stats" ? Json("""{"state":"GAME","active_game":"PPSA9957"}""") : VoidShell(r),
            out var handler));

        var snapshot = await client.ProbeAsync(CancellationToken.None);

        Assert.True(snapshot.Available);
        Assert.Equal("V1.1", snapshot.Version);
        Assert.Equal(["/api/stats", "/api/version", "/api/library"], handler.Requests.Select(request => request.RequestUri!.AbsolutePath).ToArray());
    }

    [Fact]
    public async Task A_cached_library_is_reused_until_it_expires_or_a_launch_runs()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.Zero));
        var client = new VoidShellClient(Client(VoidShell, out var handler), time: time, libraryCacheSeconds: 30);

        await client.ProbeAsync(CancellationToken.None);
        await client.ProbeAsync(CancellationToken.None);
        Assert.Equal(1, handler.Requests.Count(request => request.RequestUri!.AbsolutePath == "/api/library"));

        time.Advance(TimeSpan.FromSeconds(30));
        await client.ProbeAsync(CancellationToken.None);
        Assert.Equal(2, handler.Requests.Count(request => request.RequestUri!.AbsolutePath == "/api/library"));

        await client.LaunchAsync("PPSA99575", CancellationToken.None);
        await client.ProbeAsync(CancellationToken.None);
        Assert.Equal(3, handler.Requests.Count(request => request.RequestUri!.AbsolutePath == "/api/library"));
    }

    [Fact]
    public async Task VoidShell_lists_processes_and_skips_malformed_entries()
    {
        var client = new VoidShellClient(Client(
            _ => Json("""{"processes":[{"pid":77,"name":"pldmgr_v0.6.3.el"},{"pid":"x","name":"bad"},{"name":"nopid"},{"pid":5,"name":"ftpsrv.elf"}]}"""),
            out var handler));

        var processes = await client.ListAsync(CancellationToken.None);

        Assert.Equal([new RemoteProcess(77, "pldmgr_v0.6.3.el"), new RemoteProcess(5, "ftpsrv.elf")], processes);
        Assert.Equal("/api/processes", handler.Requests.Single().RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task An_older_VoidShell_without_the_process_api_lists_nothing()
    {
        var older = new VoidShellClient(Client(VoidShell, out _));
        var down = new VoidShellClient(Client(_ => throw new HttpRequestException("refused"), out _));

        Assert.Null(await older.ListAsync(CancellationToken.None));
        Assert.Null(await down.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task VoidShell_kill_posts_the_pid_and_needs_an_ok_status()
    {
        var accepted = new VoidShellClient(Client(_ => Json("""{"status":"ok"}"""), out var handler));
        var refused = new VoidShellClient(Client(_ => Json("""{"status":"error","error":"refused"}"""), out _));

        Assert.True(await accepted.KillAsync(77, CancellationToken.None));
        Assert.False(await refused.KillAsync(1, CancellationToken.None));
        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/kill", request.RequestUri!.AbsolutePath);
        Assert.Equal("1", Assert.Single(request.Headers.GetValues("X-VoidShell-Request")));
    }

    [Fact]
    public async Task VoidShell_that_is_something_else_or_down_is_unavailable()
    {
        var other = await new VoidShellClient(Client(_ => Json("""{"hello":1}"""), out _)).ProbeAsync(CancellationToken.None);
        var down = new VoidShellClient(Client(_ => throw new HttpRequestException("refused"), out _));

        Assert.False(other.Available);
        Assert.False((await down.ProbeAsync(CancellationToken.None)).Available);
        Assert.False((await down.LaunchAsync("PPSA99575", CancellationToken.None)).Dispatched);
    }

    [Fact]
    public async Task VoidShell_timeout_is_unavailable_and_a_cancelled_call_still_propagates()
    {
        var timedOut = new VoidShellClient(Client(_ => throw new TimeoutRejectedException("The operation didn't complete within the allowed timeout of '00:00:03'."), out _));

        var snapshot = await timedOut.ProbeAsync(CancellationToken.None);
        var launch = await timedOut.LaunchAsync("PPSA99575", CancellationToken.None);

        Assert.False(snapshot.Available);
        Assert.Contains("timeout", snapshot.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(launch.Dispatched);
        Assert.False(launch.Accepted);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAsync<TimeoutRejectedException>(() => timedOut.ProbeAsync(cancelled.Token));
        await Assert.ThrowsAsync<TimeoutRejectedException>(() => timedOut.LaunchAsync("PPSA99575", cancelled.Token));
    }
}
