namespace PS5LM.Companion.App;

/// <summary>Probes the app's own <c>/health</c> endpoint for the container HEALTHCHECK.</summary>
internal static class HealthProbe
{
    private const string DefaultUrl = "http://localhost:8080";

    public static async Task<int> RunAsync()
    {
        var first = ResolveBaseUrl(
            PreferredUrls(Environment.GetEnvironmentVariable("URLS"), Environment.GetEnvironmentVariable("ASPNETCORE_URLS")),
            PreferredHttpPorts(Environment.GetEnvironmentVariable("HTTP_PORTS"), Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")));

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            using var response = await client.GetAsync(new Uri(new Uri(first), "/health"));
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            return 1;
        }
    }

    /// <summary>The host reads <c>URLS</c> as configuration and gives it precedence over <c>ASPNETCORE_URLS</c>.</summary>
    internal static string? PreferredUrls(string? urls, string? aspNetCoreUrls) =>
        string.IsNullOrWhiteSpace(urls) ? aspNetCoreUrls : urls;

    /// <summary>Kestrel gives the unprefixed <c>HTTP_PORTS</c> priority over <c>ASPNETCORE_HTTP_PORTS</c>.</summary>
    internal static string? PreferredHttpPorts(string? unprefixed, string? prefixed) =>
        string.IsNullOrWhiteSpace(unprefixed) ? prefixed : unprefixed;

    /// <summary>
    /// The address the container's own listener answers on: the first of <c>URLS</c> (else <c>ASPNETCORE_URLS</c>), else the first of the
    /// <c>HTTP_PORTS</c> list, else port 8080. Wildcard hosts (<c>+</c>, <c>*</c>, <c>0.0.0.0</c>, <c>[::]</c>) become <c>localhost</c>.
    /// </summary>
    internal static string ResolveBaseUrl(string? urls, string? httpPorts)
    {
        var entry = (urls ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (entry is null)
        {
            var port = (httpPorts ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            return port is not null && int.TryParse(port, out var number) && number is > 0 and <= 65535
                ? $"http://localhost:{number}"
                : DefaultUrl;
        }

        var resolved = entry
            .Replace("0.0.0.0", "localhost", StringComparison.Ordinal)
            .Replace("[::]", "localhost", StringComparison.Ordinal)
            .Replace("+", "localhost", StringComparison.Ordinal)
            .Replace("*", "localhost", StringComparison.Ordinal);
        return Uri.TryCreate(resolved, UriKind.Absolute, out _) ? resolved : DefaultUrl;
    }
}
