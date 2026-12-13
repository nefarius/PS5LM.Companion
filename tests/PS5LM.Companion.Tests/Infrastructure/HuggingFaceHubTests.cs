using System.Net;
using System.Net.Http.Headers;
using System.Text;

using PS5LM.Companion.Core.Transfers;
using PS5LM.Companion.Infrastructure.Hub;
using PS5LM.Companion.Tests.Support;

using Refit;

namespace PS5LM.Companion.Tests.Infrastructure;

public sealed class HuggingFaceHubTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ps5lm-tests", Guid.NewGuid().ToString("N"));

    public HuggingFaceHubTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HuggingFaceHub Hub(StubHandler handler) =>
        new(RestService.For<IHuggingFaceApi>(new HttpClient(handler) { BaseAddress = new Uri("https://hf.test") }), new StubHttpClientFactory(handler));

    [Fact]
    public async Task Search_asks_for_gguf_repositories_ordered_by_downloads()
    {
        var handler = new StubHandler(_ => Json("""[{"id":"a/b-GGUF","downloads":5},{"downloads":1}]"""));

        var repos = await Hub(handler).SearchAsync("qwen", CancellationToken.None);

        Assert.Equal([new HubRepo("a/b-GGUF", 5)], repos);
        var query = handler.Requests.Single().RequestUri!.Query;
        Assert.Contains("search=qwen", query);
        Assert.Contains("filter=gguf", query);
        Assert.Contains("sort=downloads", query);
        Assert.Contains("limit=30", query);
        Assert.Contains("expand=gguf", query);
        Assert.Contains("expand=downloads", query);
    }

    [Fact]
    public async Task Search_keeps_the_parameter_count_and_architecture()
    {
        var handler = new StubHandler(_ => Json("""
            [{"id":"a/b-GGUF","downloads":5,"gguf":{"total":1234,"architecture":"llama","context_length":8192,"chat_template":"ignored"}}]
            """));

        var repos = await Hub(handler).SearchAsync("qwen", CancellationToken.None);

        Assert.Equal([new HubRepo("a/b-GGUF", 5, 1234, "llama")], repos);
    }

    [Theory]
    [InlineData("Qwen3.8-27B-UD-Q2_K_XL.gguf", true)]
    [InlineData("model-00001-of-00003.gguf", true)]
    [InlineData("mmproj-F16.gguf", false)]
    [InlineData("MMPROJ-model.gguf", false)]
    [InlineData("imatrix_unsloth.gguf", false)]
    public void Projectors_and_importance_matrices_are_not_loadable_models(string name, bool loadable) =>
        Assert.Equal(loadable, new HubFile(name, 1, null).IsLoadableModel);

    [Fact]
    public async Task Listing_keeps_top_level_gguf_files_with_their_lfs_size_and_hash()
    {
        var handler = new StubHandler(_ => Json("""
            [
              {"type":"file","path":"b-Q8.gguf","size":134,"lfs":{"oid":"abc123","size":900}},
              {"type":"file","path":"a-Q4.GGUF","size":50},
              {"type":"file","path":"README.md","size":10},
              {"type":"file","path":"sub/x.gguf","size":10},
              {"type":"directory","path":"dir.gguf","size":0}
            ]
            """));

        var files = await Hub(handler).ListFilesAsync("owner/name", CancellationToken.None);

        Assert.Equal([new HubFile("a-Q4.GGUF", 50, null), new HubFile("b-Q8.gguf", 900, "abc123")], files);
        Assert.Equal("/api/models/owner/name/tree/main", handler.Requests.Single().RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task A_failing_hub_is_reported_as_unavailable()
    {
        var handler = new StubHandler(_ => Json("{}", HttpStatusCode.ServiceUnavailable));

        await Assert.ThrowsAsync<HubUnavailableException>(() => Hub(handler).SearchAsync("x", CancellationToken.None));
        await Assert.ThrowsAsync<HubUnavailableException>(() => Hub(handler).ListFilesAsync("a/b", CancellationToken.None));
    }

    [Fact]
    public async Task A_resilience_timeout_or_open_circuit_is_reported_as_unavailable()
    {
        var timeout = new StubHandler(_ => throw new Polly.Timeout.TimeoutRejectedException("timed out"));
        var broken = new StubHandler(_ => throw new Polly.CircuitBreaker.BrokenCircuitException("open"));

        await Assert.ThrowsAsync<HubUnavailableException>(() => Hub(timeout).SearchAsync("x", CancellationToken.None));
        await Assert.ThrowsAsync<HubUnavailableException>(() => Hub(broken).ListFilesAsync("a/b", CancellationToken.None));
    }

    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_stalled_download_fails_with_an_io_error_instead_of_blocking_forever()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) });
        var hub = new HuggingFaceHub(RestService.For<IHuggingFaceApi>(new HttpClient(handler) { BaseAddress = new Uri("https://hf.test") }), new StubHttpClientFactory(handler))
        {
            IdleTimeout = TimeSpan.FromMilliseconds(100),
        };

        await Assert.ThrowsAsync<IOException>(() => hub.DownloadAsync("a/b", "m.gguf", Path.Combine(_dir, "m.gguf"), null, CancellationToken.None));
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task A_hub_that_never_sends_headers_fails_with_an_io_error()
    {
        var handler = new HangingHandler();
        var hub = new HuggingFaceHub(RestService.For<IHuggingFaceApi>(new HttpClient(handler) { BaseAddress = new Uri("https://hf.test") }), new StubHttpClientFactory(handler))
        {
            HeaderTimeout = TimeSpan.FromMilliseconds(100),
        };

        await Assert.ThrowsAsync<IOException>(() => hub.DownloadAsync("a/b", "m.gguf", Path.Combine(_dir, "m.gguf"), null, CancellationToken.None));
    }

    [Fact]
    public async Task Caller_cancellation_of_a_stalled_download_is_still_cancellation()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Hub(handler).DownloadAsync("a/b", "m.gguf", Path.Combine(_dir, "m.gguf"), null, cts.Token));
    }

    [Fact]
    public async Task A_fresh_download_writes_the_whole_body()
    {
        var path = Path.Combine(_dir, "m.gguf");
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(FakeHub.Content) });

        await Hub(handler).DownloadAsync("a/b", "m.gguf", path, null, CancellationToken.None);

        Assert.Equal(FakeHub.Content, await File.ReadAllBytesAsync(path));
        Assert.Null(handler.Requests.Single().Headers.Range);
        Assert.Equal("/a/b/resolve/main/m.gguf", handler.Requests.Single().RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task A_partial_file_is_resumed_with_a_range_request()
    {
        var path = Path.Combine(_dir, "m.gguf");
        await File.WriteAllBytesAsync(path, FakeHub.Content[..2000]);
        var handler = new StubHandler(_ => Partial(2000));

        await Hub(handler).DownloadAsync("a/b", "m.gguf", path, null, CancellationToken.None);

        Assert.Equal(new RangeHeaderValue(2000, null).ToString(), handler.Requests.Single().Headers.Range!.ToString());
        Assert.Equal(FakeHub.Content, await File.ReadAllBytesAsync(path));
    }

    private static HttpResponseMessage Partial(long from)
    {
        var content = new ByteArrayContent(FakeHub.Content[(int)from..]);
        content.Headers.ContentRange = new ContentRangeHeaderValue(from, FakeHub.Content.Length - 1, FakeHub.Content.Length);
        return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
    }

    [Fact]
    public async Task A_partial_response_that_starts_elsewhere_is_discarded_and_the_file_restarted()
    {
        var path = Path.Combine(_dir, "m.gguf");
        await File.WriteAllBytesAsync(path, FakeHub.Content[..2000]);
        var handler = new StubHandler(request => request.Headers.Range is null
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(FakeHub.Content) }
            : Partial(1000));

        await Hub(handler).DownloadAsync("a/b", "m.gguf", path, null, CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(FakeHub.Content, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task A_restart_answered_with_another_offset_fails_instead_of_truncating_the_file()
    {
        var path = Path.Combine(_dir, "m.gguf");
        await File.WriteAllBytesAsync(path, FakeHub.Content[..2000]);
        var handler = new StubHandler(_ => Partial(1000));

        await Assert.ThrowsAsync<IOException>(() => Hub(handler).DownloadAsync("a/b", "m.gguf", path, null, CancellationToken.None));

        Assert.Equal(FakeHub.Content[..2000], await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task A_restart_after_a_416_answered_with_another_offset_fails_instead_of_truncating_the_file()
    {
        var path = Path.Combine(_dir, "m.gguf");
        await File.WriteAllBytesAsync(path, [.. FakeHub.Content, 1, 2, 3]);
        var handler = new StubHandler(request =>
        {
            if (request.Headers.Range is { } range && range.Ranges.Single().From > 0)
            {
                var refused = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent([]) };
                refused.Content.Headers.ContentRange = new ContentRangeHeaderValue(FakeHub.Content.Length);
                return refused;
            }

            return Partial(1000);
        });

        await Assert.ThrowsAsync<IOException>(() => Hub(handler).DownloadAsync("a/b", "m.gguf", path, null, CancellationToken.None));

        Assert.Equal([.. FakeHub.Content, 1, 2, 3], await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task A_restart_after_a_416_answered_without_a_body_fails_instead_of_emptying_the_file()
    {
        var path = Path.Combine(_dir, "m.gguf");
        await File.WriteAllBytesAsync(path, [.. FakeHub.Content, 1, 2, 3]);
        var handler = new StubHandler(request =>
        {
            if (request.Headers.Range is not null)
            {
                var refused = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent([]) };
                refused.Content.Headers.ContentRange = new ContentRangeHeaderValue(FakeHub.Content.Length);
                return refused;
            }

            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        await Assert.ThrowsAsync<IOException>(() => Hub(handler).DownloadAsync("a/b", "m.gguf", path, null, CancellationToken.None));

        Assert.Equal([.. FakeHub.Content, 1, 2, 3], await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task A_local_file_longer_than_the_remote_one_is_restarted_after_a_416()
    {
        var path = Path.Combine(_dir, "m.gguf");
        await File.WriteAllBytesAsync(path, [.. FakeHub.Content, 1, 2, 3]);
        var handler = new StubHandler(request =>
        {
            if (request.Headers.Range is not null)
            {
                var refused = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent([]) };
                refused.Content.Headers.ContentRange = new ContentRangeHeaderValue(FakeHub.Content.Length);
                return refused;
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(FakeHub.Content) };
        });

        await Hub(handler).DownloadAsync("a/b", "m.gguf", path, null, CancellationToken.None);

        Assert.Equal(FakeHub.Content, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Caller_cancellation_of_a_listing_is_not_a_hub_outage()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Hub(handler).ListFilesAsync("a/b", cts.Token));
    }

    [Fact]
    public async Task A_server_that_ignores_the_range_restarts_instead_of_corrupting_the_file()
    {
        var path = Path.Combine(_dir, "m.gguf");
        await File.WriteAllBytesAsync(path, FakeHub.Content[..2000]);
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(FakeHub.Content) });

        await Hub(handler).DownloadAsync("a/b", "m.gguf", path, null, CancellationToken.None);

        Assert.Equal(FakeHub.Content, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task A_complete_partial_file_answered_with_416_is_left_for_verification()
    {
        var path = Path.Combine(_dir, "m.gguf");
        await File.WriteAllBytesAsync(path, FakeHub.Content);
        long reported = 0;
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));

        await Hub(handler).DownloadAsync("a/b", "m.gguf", path, new Progress<long>(b => reported = b), CancellationToken.None);

        Assert.Equal(FakeHub.Content, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task A_stalled_header_fails_with_an_io_error_instead_of_blocking_forever()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) });
        var hub = new HuggingFaceHub(RestService.For<IHuggingFaceApi>(new HttpClient(handler) { BaseAddress = new Uri("https://hf.test") }), new StubHttpClientFactory(handler))
        {
            IdleTimeout = TimeSpan.FromMilliseconds(100),
        };

        await using var stream = await hub.OpenHeaderAsync("a/b", "m.gguf", CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            var buffer = new byte[16];
            while (await stream.ReadAsync(buffer) > 0)
            {
            }
        });
    }

    [Fact]
    public async Task Caller_cancellation_of_a_stalled_header_is_still_cancellation()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) });
        var hub = new HuggingFaceHub(RestService.For<IHuggingFaceApi>(new HttpClient(handler) { BaseAddress = new Uri("https://hf.test") }), new StubHttpClientFactory(handler))
        {
            IdleTimeout = TimeSpan.FromSeconds(60),
        };
        await using var stream = await hub.OpenHeaderAsync("a/b", "m.gguf", CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            var buffer = new byte[16];
            while (await stream.ReadAsync(buffer, cts.Token) > 0)
            {
            }
        });
    }

    [Fact]
    public async Task A_header_request_asks_for_the_first_16_mib_and_stops_there()
    {
        var body = new EndlessStream();
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new StreamContent(body),
        });

        await using var stream = await Hub(handler).OpenHeaderAsync("a/b", "m.gguf", CancellationToken.None);
        var buffer = new byte[64 * 1024];
        long read = 0;
        while (true)
        {
            var n = await stream.ReadAsync(buffer);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        Assert.Equal(HuggingFaceHub.HeaderBytes, read);
        Assert.Equal(HuggingFaceHub.HeaderBytes, body.Served);
        Assert.Equal(new RangeHeaderValue(0, HuggingFaceHub.HeaderBytes - 1).ToString(), handler.Requests.Single().Headers.Range!.ToString());
        Assert.Equal("/a/b/resolve/main/m.gguf", handler.Requests.Single().RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task A_header_request_sends_the_token_for_a_gated_repository()
    {
        var inner = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([1, 2, 3]) });
        var auth = new HuggingFaceAuthHandler(Microsoft.Extensions.Options.Options.Create(new HuggingFaceOptions { Token = "hf_secret" }))
        {
            InnerHandler = inner,
        };
        var hub = new HuggingFaceHub(
            RestService.For<IHuggingFaceApi>(new HttpClient(inner) { BaseAddress = new Uri("https://hf.test") }),
            new StubHttpClientFactory(auth));

        await using var stream = await hub.OpenHeaderAsync("owner/gated", "m.gguf", CancellationToken.None);
        Assert.Equal(3, stream.Read(new byte[8], 0, 8));

        Assert.Equal("Bearer", inner.Requests.Single().Headers.Authorization?.Scheme);
        Assert.Equal("hf_secret", inner.Requests.Single().Headers.Authorization?.Parameter);
    }

    [Fact]
    public async Task A_refused_header_is_reported_as_unavailable()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        await Assert.ThrowsAsync<HubUnavailableException>(() => Hub(handler).OpenHeaderAsync("a/b", "m.gguf", CancellationToken.None));
    }

    private sealed class EndlessStream : Stream
    {
        public long Served { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = Math.Min(buffer.Length, 4096);
            Served += n;
            return new ValueTask<int>(n);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_refused_download_throws()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Hub(handler).DownloadAsync("a/b", "m.gguf", Path.Combine(_dir, "m.gguf"), null, CancellationToken.None));
    }
}
