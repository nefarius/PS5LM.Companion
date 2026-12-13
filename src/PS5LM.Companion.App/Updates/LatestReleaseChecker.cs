using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;

using PS5LM.Companion.Core.Updates;

namespace PS5LM.Companion.App.Updates;

/// <summary>
/// Compares the running assembly with the latest stable GitHub Release.
/// Network and payload failures leave the local version visible and do not report an update.
/// </summary>
internal sealed class LatestReleaseChecker : IDisposable
{
    public const string HttpClientName = "GitHubReleases";

    public static readonly Uri LatestReleaseUri = new(
        "https://api.github.com/repos/nefarius/PS5LM.Companion/releases/latest");

    public static readonly TimeSpan DefaultCacheLifetime = TimeSpan.FromHours(1);

    /// <summary>
    /// A failed lookup (offline, rate limited, GitHub having a bad minute) is retried after this long instead of being
    /// remembered for a whole <see cref="DefaultCacheLifetime"/>.
    /// </summary>
    public static readonly TimeSpan DefaultFailureRetry = TimeSpan.FromMinutes(5);

    private readonly Func<HttpClient> _createClient;
    private readonly bool _ownsClients;
    private readonly ILogger? _logger;
    private readonly IAssemblyVersionSource _versions;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _cacheLifetime;
    private readonly TimeSpan _failureRetry;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly object _cacheGate = new();
    private VersionCheckStatus? _cached;
    private DateTimeOffset _cachedAt;

    /// <summary>Uses one client for every fetch and disposes it with the checker.</summary>
    public LatestReleaseChecker(
        HttpClient httpClient,
        IAssemblyVersionSource versions,
        TimeProvider? timeProvider = null,
        TimeSpan? cacheLifetime = null,
        ILogger<LatestReleaseChecker>? logger = null,
        TimeSpan? failureRetry = null)
        : this(CheckedClient(httpClient), false, versions, timeProvider, cacheLifetime, logger, failureRetry)
    {
    }

    /// <summary>
    /// Creates a client per fetch from the factory, so a long-lived singleton does not pin one handler (and its DNS answer)
    /// for the life of the process.
    /// </summary>
    public LatestReleaseChecker(
        IHttpClientFactory httpClients,
        IAssemblyVersionSource versions,
        TimeProvider? timeProvider = null,
        TimeSpan? cacheLifetime = null,
        ILogger<LatestReleaseChecker>? logger = null,
        TimeSpan? failureRetry = null)
        : this(FromFactory(httpClients), true, versions, timeProvider, cacheLifetime, logger, failureRetry)
    {
    }

    private LatestReleaseChecker(
        Func<HttpClient> createClient,
        bool ownsClients,
        IAssemblyVersionSource versions,
        TimeProvider? timeProvider,
        TimeSpan? cacheLifetime,
        ILogger? logger,
        TimeSpan? failureRetry)
    {
        ArgumentNullException.ThrowIfNull(versions);
        if (cacheLifetime is { } lifetime && lifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cacheLifetime));
        }

        if (failureRetry is { } retry && retry <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(failureRetry));
        }

        _createClient = createClient;
        _ownsClients = ownsClients;
        _logger = logger;
        _versions = versions;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cacheLifetime = cacheLifetime ?? DefaultCacheLifetime;
        _failureRetry = failureRetry ?? DefaultFailureRetry;
    }

    private static Func<HttpClient> CheckedClient(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        return () => httpClient;
    }

    private static Func<HttpClient> FromFactory(IHttpClientFactory httpClients)
    {
        ArgumentNullException.ThrowIfNull(httpClients);
        return () => httpClients.CreateClient(HttpClientName);
    }

    public static void ConfigureClient(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        client.Timeout = TimeSpan.FromSeconds(10);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PS5LM.Companion");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    /// <summary>Returns the running version without contacting GitHub.</summary>
    public VersionCheckStatus GetLocalStatus() => LocalOnly(TryReadLocalVersion());

    /// <summary>
    /// Returns the cached comparison, fetching the latest stable release when the cache is empty or expired.
    /// </summary>
    public async Task<VersionCheckStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var cached = TryGetCached();
        if (cached is not null)
        {
            return cached;
        }

        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            cached = TryGetCached();
            if (cached is not null)
            {
                return cached;
            }

            var status = await FetchAsync(cancellationToken);
            Store(status);
            return status;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    /// <summary>
    /// Fetches the latest stable release even when a cached comparison is still fresh, then replaces the cache.
    /// </summary>
    public async Task<VersionCheckStatus> RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            var status = await FetchAsync(cancellationToken);
            Store(status);
            return status;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public void Dispose()
    {
        if (!_ownsClients)
        {
            _createClient().Dispose();
        }

        _refreshLock.Dispose();
    }

    private async Task<VersionCheckStatus> FetchAsync(CancellationToken cancellationToken)
    {
        var localVersion = TryReadLocalVersion();
        var client = _createClient();
        try
        {
            using var response = await client.GetAsync(LatestReleaseUri, cancellationToken);
            response.EnsureSuccessStatusCode();

            var release = await response.Content.ReadFromJsonAsync<GitHubLatestRelease>(cancellationToken);
            if (release is null)
            {
                return LocalOnly(localVersion, checkFailed: true);
            }

            if (string.IsNullOrWhiteSpace(release.TagName))
            {
                return LocalOnly(localVersion, checkFailed: true);
            }

            if (!SemanticVersion.TryParse(release.TagName, out _))
            {
                return LocalOnly(localVersion, checkFailed: true);
            }

            if (release.Draft
                || release.Prerelease
                || !SemanticVersion.IsNewer(release.TagName, localVersion))
            {
                return LocalOnly(localVersion);
            }

            return new VersionCheckStatus(localVersion, release.TagName.Trim(), true, TryHttps(release.HtmlUrl));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Checking {Uri} for the latest release failed; retrying in {Minutes} minutes", LatestReleaseUri, _failureRetry.TotalMinutes);
            return LocalOnly(localVersion, checkFailed: true);
        }
        finally
        {
            if (_ownsClients)
            {
                client.Dispose();
            }
        }
    }

    private string? TryReadLocalVersion()
    {
        try
        {
            var version = _versions.TryGetVersion();
            return string.IsNullOrWhiteSpace(version) ? null : version.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private VersionCheckStatus? TryGetCached()
    {
        lock (_cacheGate)
        {
            if (_cached is null)
            {
                return null;
            }

            var age = _timeProvider.GetUtcNow() - _cachedAt;
            var lifetime = _cached.CheckFailed ? TimeSpan.FromTicks(Math.Min(_failureRetry.Ticks, _cacheLifetime.Ticks)) : _cacheLifetime;
            if (age < TimeSpan.Zero || age >= lifetime)
            {
                return null;
            }

            return _cached;
        }
    }

    private void Store(VersionCheckStatus status)
    {
        lock (_cacheGate)
        {
            _cached = status;
            _cachedAt = _timeProvider.GetUtcNow();
        }
    }

    private static Uri? TryHttps(string? raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        return uri;
    }

    private static VersionCheckStatus LocalOnly(string? localVersion, bool checkFailed = false) =>
        new(localVersion, null, false, null, checkFailed);

    private sealed class GitHubLatestRelease
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; set; }

        [JsonPropertyName("draft")]
        public bool Draft { get; set; }

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; set; }
    }
}
