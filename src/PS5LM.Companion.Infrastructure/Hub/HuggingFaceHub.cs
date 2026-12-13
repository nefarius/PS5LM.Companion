using System.Buffers;
using System.Net;
using System.Net.Http.Headers;

using PS5LM.Companion.Core.Transfers;

using Refit;

namespace PS5LM.Companion.Infrastructure.Hub;

/// <summary><see cref="IModelHub"/> over Hugging Face: search and listings through Refit, downloads streamed with resume.</summary>
public sealed class HuggingFaceHub(IHuggingFaceApi api, IHttpClientFactory httpClients) : IModelHub
{
    public const string DownloadClientName = "huggingface-download";

    private const int BufferSize = 1 << 20;

    /// <summary>The same number of results PS5LM's own model page asks for.</summary>
    private const int SearchLimit = 30;

    /// <summary>The first bytes of a GGUF, which hold its metadata. The same cap PS5LM's model page uses.</summary>
    public const int HeaderBytes = 16 * 1024 * 1024;

    /// <summary>How long a download may receive nothing before it is treated as dropped.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long to wait for the response headers of a download request.</summary>
    public TimeSpan HeaderTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public async Task<IReadOnlyList<HubRepo>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        var models = await Hub(() => api.SearchAsync(query, "gguf", "downloads", "-1", SearchLimit, cancellationToken), cancellationToken);
        return models
            .Where(m => !string.IsNullOrEmpty(m.Id))
            .Select(m => new HubRepo(m.Id!, m.Downloads, m.Gguf?.Total is > 0 and var total ? total : null, m.Gguf?.Architecture))
            .ToList();
    }

    public async Task<Stream> OpenHeaderAsync(string repo, string fileName, CancellationToken cancellationToken)
    {
        var http = httpClients.CreateClient(DownloadClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/{repo}/resolve/main/{Uri.EscapeDataString(fileName)}");
        request.Headers.Range = new RangeHeaderValue(0, HeaderBytes - 1);

        HttpResponseMessage response;
        try
        {
            response = await SendWithHeaderTimeoutAsync(http, request, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or IOException or TaskCanceledException)
        {
            http.Dispose();
            throw new HubUnavailableException($"The model hub did not answer: {ex.Message}", ex);
        }
        catch
        {
            http.Dispose();
            throw;
        }

        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            http.Dispose();
            throw new HubUnavailableException($"The model hub did not answer: {(int)response.StatusCode}.");
        }

        try
        {
            var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            return new BoundedResponseStream(http, response, body, HeaderBytes, IdleTimeout);
        }
        catch
        {
            response.Dispose();
            http.Dispose();
            throw;
        }
    }

    public async Task<IReadOnlyList<HubFile>> ListFilesAsync(string repo, CancellationToken cancellationToken)
    {
        var tree = await Hub(() => api.TreeAsync(repo, cancellationToken), cancellationToken);
        return tree
            .Where(e => e is { Type: "file", Path: not null } && e.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && !e.Path.Contains('/', StringComparison.Ordinal))
            .Select(e => new HubFile(e.Path!, e.Lfs?.Size > 0 ? e.Lfs.Size : e.Size, e.Lfs?.Oid))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task<T> Hub<T>(Func<Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call();
        }
        // The caller's own cancellation is not the hub being unavailable: it propagates as cancellation.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is ApiException or ApiRequestException or HttpRequestException or TaskCanceledException or Polly.ExecutionRejectedException)
        {
            throw new HubUnavailableException($"The model hub did not answer: {ex.Message}", ex);
        }
    }

    public async Task DownloadAsync(
        string repo,
        string fileName,
        string destinationPath,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var existing = File.Exists(destinationPath) ? new FileInfo(destinationPath).Length : 0;

        using var http = httpClients.CreateClient(DownloadClientName);
        var response = await RequestAsync(http, repo, fileName, existing, cancellationToken);
        try
        {
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                // "bytes */total": the partial file holds everything when it is exactly that long, and verification decides
                // whether it is right. A file of any other length (or a remote that shrank) is not a prefix of the model.
                var remoteSize = response.Content.Headers.ContentRange?.Length;
                if (remoteSize is null || remoteSize == existing)
                {
                    progress?.Report(existing);
                    return;
                }

                response.Dispose();
                existing = 0;
                response = await RestartAsync(http, repo, fileName, cancellationToken);
            }
            else if (response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.From != existing)
            {
                // The body starts somewhere else than the end of the partial file: appending it would corrupt the model.
                response.Dispose();
                existing = 0;
                response = await RestartAsync(http, repo, fileName, cancellationToken);
            }

            await CopyAsync(response, destinationPath, existing, progress, cancellationToken);
        }
        finally
        {
            response.Dispose();
        }
    }

    /// <summary>
    /// Requests the whole file again. The answer must be the full body: a <c>206</c> that starts anywhere but at zero
    /// would be written over the truncated file as if it were the beginning, and a bodyless success such as <c>204</c>
    /// would truncate it to an empty file. Only <c>200</c> or a <c>206</c> from zero is accepted; an error status is
    /// returned for the caller to raise.
    /// </summary>
    private async Task<HttpResponseMessage> RestartAsync(HttpClient http, string repo, string fileName, CancellationToken cancellationToken)
    {
        var response = await RequestAsync(http, repo, fileName, 0, cancellationToken);
        if (response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.From != 0)
        {
            response.Dispose();
            throw new IOException("The model hub answered a request for the whole file with a partial body that does not start at its beginning.");
        }

        if (response.IsSuccessStatusCode && response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new IOException($"The model hub answered a request for the whole file with status {status} instead of its content.");
        }

        return response;
    }

    private async Task<HttpResponseMessage> RequestAsync(HttpClient http, string repo, string fileName, long from, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/{repo}/resolve/main/{Uri.EscapeDataString(fileName)}");
        if (from > 0)
        {
            request.Headers.Range = new RangeHeaderValue(from, null);
        }

        return await SendWithHeaderTimeoutAsync(http, request, cancellationToken);
    }

    private async Task CopyAsync(HttpResponseMessage response, string destinationPath, long existing, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        response.EnsureSuccessStatusCode();

        // A server that ignores Range answers 200 with the whole body: start over rather than corrupt the file.
        var append = response.StatusCode == HttpStatusCode.PartialContent && existing > 0;
        var total = append ? existing : 0;

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var target = new FileStream(
            destinationPath,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            BufferSize,
            useAsync: true);

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            int read;
            while ((read = await ReadWithIdleTimeoutAsync(source, buffer, cancellationToken)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                total += read;
                progress?.Report(total);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<HttpResponseMessage> SendWithHeaderTimeoutAsync(HttpClient http, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var headers = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        headers.CancelAfter(HeaderTimeout);
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"The model hub sent no response within {HeaderTimeout.TotalSeconds:0} seconds.");
        }
    }

    /// <summary>
    /// Reads with a per-read idle timeout, so a connection that stalls without closing cannot block the single
    /// transfer worker forever. A timeout is an <see cref="IOException"/> (a failed transfer that can be retried),
    /// while the caller's own cancellation still propagates as cancellation.
    /// </summary>
    private async Task<int> ReadWithIdleTimeoutAsync(Stream source, byte[] buffer, CancellationToken cancellationToken)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idle.CancelAfter(IdleTimeout);
        try
        {
            return await source.ReadAsync(buffer, idle.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"The download stalled: no data for {IdleTimeout.TotalSeconds:0} seconds.");
        }
    }

    /// <summary>
    /// The response body, capped so a server that ignores <c>Range</c> cannot stream a whole model, and disposed
    /// together with the client that owns the connection. Each read uses the same idle timeout as a download.
    /// </summary>
    private sealed class BoundedResponseStream(HttpClient client, HttpResponseMessage response, Stream inner, long limit, TimeSpan idleTimeout) : Stream
    {
        private long _remaining = limit;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0 || buffer.Length == 0)
            {
                return 0;
            }

            var slice = buffer[..(int)Math.Min(buffer.Length, _remaining)];
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            idle.CancelAfter(idleTimeout);
            int read;
            try
            {
                read = await inner.ReadAsync(slice, idle.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException($"The download stalled: no data for {idleTimeout.TotalSeconds:0} seconds.");
            }

            _remaining -= read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
                client.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            response.Dispose();
            client.Dispose();
            await base.DisposeAsync();
        }
    }
}
