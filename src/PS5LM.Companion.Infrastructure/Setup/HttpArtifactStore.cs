using System.Collections.Concurrent;
using System.Security.Cryptography;

using PS5LM.Companion.Core.Setup;

namespace PS5LM.Companion.Infrastructure.Setup;

/// <summary>
/// Downloads artifacts into a cache directory. A cached file is reused only when its SHA-256 still matches;
/// a download that does not match the pinned hash is deleted and reported. Each fetch writes a unique
/// temporary file so concurrent callers cannot share a <c>.part</c> path.
/// </summary>
public sealed class HttpArtifactStore(HttpClient http, string cacheDirectory) : IArtifactStore
{
    /// <summary>One fetch per cache file at a time: a second caller waits and then finds the finished file.</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _flights = new(StringComparer.OrdinalIgnoreCase);

    public async Task<string> FetchAsync(string url, string sha256, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(sha256) || sha256.Length < 12)
        {
            throw new ArgumentException("A SHA-256 of at least 12 hex digits is required to name the cache file.", nameof(sha256));
        }

        Directory.CreateDirectory(cacheDirectory);
        var name = Path.GetFileName(new Uri(url).AbsolutePath);
        var prefix = sha256[..12].ToLowerInvariant();
        var path = Path.Combine(cacheDirectory, $"{prefix}-{name}");
        var flight = _flights.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        await flight.WaitAsync(cancellationToken);
        try
        {
            return await FetchCoreAsync(url, sha256, path, cancellationToken);
        }
        finally
        {
            flight.Release();
        }
    }

    private async Task<string> FetchCoreAsync(string url, string sha256, string path, CancellationToken cancellationToken)
    {
        if (File.Exists(path) && string.Equals(await HashAsync(path, cancellationToken), sha256, StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        var part = $"{path}.{Guid.NewGuid():N}.part";
        try
        {
            using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var target = File.Create(part);
                await source.CopyToAsync(target, cancellationToken);
            }

            var actual = await HashAsync(part, cancellationToken);
            if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"{url} has SHA-256 {actual}, expected {sha256}.");
            }

            File.Move(part, path, overwrite: true);
            return path;
        }
        finally
        {
            try
            {
                File.Delete(part);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A locked temporary file must not hide the real outcome of the fetch; it is a unique name nobody reuses.
            }
        }
    }

    private static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
    }
}
