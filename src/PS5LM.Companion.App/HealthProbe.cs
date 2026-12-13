using System.Net;
using System.Net.Sockets;

namespace PS5LM.Companion.App;

/// <summary>Probes the app's own <c>/health</c> endpoint for the container HEALTHCHECK.</summary>
internal static class HealthProbe
{
    private const string DefaultUrl = "http://localhost:8080";

    /// <summary>What Kestrel listens on when no URL or port is configured at all.</summary>
    private const string KestrelDefaultUrl = "http://localhost:5000";

    public static async Task<int> RunAsync()
    {
        var urls = PreferredUrls(
            Environment.GetEnvironmentVariable("URLS"),
            Environment.GetEnvironmentVariable("DOTNET_URLS"),
            Environment.GetEnvironmentVariable("ASPNETCORE_URLS"));
        var first = ResolveBaseUrl(
            SelectUrls(
                ConfiguredEndpointUrls(EnvironmentVariables()),
                urls,
                IsTrue(Environment.GetEnvironmentVariable("ASPNETCORE_PREFERHOSTINGURLS"))),
            PreferredHttpPorts(
                Environment.GetEnvironmentVariable("HTTP_PORTS"),
                Environment.GetEnvironmentVariable("DOTNET_HTTP_PORTS"),
                Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")));

        return await ProbeAsync(first);
    }

    internal static async Task<int> ProbeAsync(string first)
    {
        try
        {
            // The request keeps the configured authority (Host header, TLS server name, certificate check); only the
            // connection goes to this container, never through a proxy from HTTP_PROXY.
            using var handler = new SocketsHttpHandler { UseProxy = false, ConnectCallback = ConnectAsync };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
            using var response = await client.GetAsync(new Uri(new Uri(first), "/health"));
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            return 1;
        }
    }

    /// <summary>
    /// A DNS name other than <c>localhost</c> makes Kestrel bind every interface, and the name may not resolve inside
    /// the container: connect to loopback instead. IP addresses and <c>localhost</c> connect as written.
    /// </summary>
    internal static bool ConnectsViaLoopback(string host) =>
        Uri.CheckHostName(host) == UriHostNameType.Dns && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase);

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var endpoint = context.DnsEndPoint;
        var target = ConnectsViaLoopback(endpoint.Host) ? new DnsEndPoint("localhost", endpoint.Port) : endpoint;
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(target, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The host reads <c>URLS</c> as configuration and gives it precedence over <c>DOTNET_URLS</c>, which is loaded after
    /// (so wins over) <c>ASPNETCORE_URLS</c>. Pass the values in that order. A variable that is set but empty still wins, as
    /// it does in the host's configuration: the result is then empty and <see cref="ResolveBaseUrl"/> falls back to the port list.
    /// </summary>
    internal static string? PreferredUrls(params string?[] inPriorityOrder) =>
        inPriorityOrder.FirstOrDefault(value => value is not null);

    /// <summary>
    /// Kestrel listens on its configured endpoints instead of the hosting URLs, unless <c>preferHostingUrls</c>
    /// (<c>ASPNETCORE_PREFERHOSTINGURLS</c>) is set and hosting URLs exist.
    /// </summary>
    internal static string? SelectUrls(string? endpointUrls, string? hostingUrls, bool preferHostingUrls) =>
        preferHostingUrls && !string.IsNullOrWhiteSpace(hostingUrls) ? hostingUrls : endpointUrls ?? hostingUrls;

    internal static bool IsTrue(string? value) =>
        value is not null && (value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) || value.Trim() == "1");

    /// <summary>
    /// Kestrel gives the unprefixed <c>HTTP_PORTS</c> priority over <c>DOTNET_HTTP_PORTS</c>, which takes priority over
    /// <c>ASPNETCORE_HTTP_PORTS</c>. Pass the values in that order. A variable that is set but empty still wins, as it does
    /// in the host's configuration: it means no ports from any source.
    /// </summary>
    internal static string? PreferredHttpPorts(params string?[] inPriorityOrder) =>
        inPriorityOrder.FirstOrDefault(value => value is not null);

    /// <summary>
    /// The <c>Url</c> of every endpoint set through <c>Kestrel__Endpoints__{name}__Url</c>, in name order, joined by <c>;</c>.
    /// Kestrel listens on these instead of <c>URLS</c> when any is configured. Null when none is.
    /// </summary>
    internal static string? ConfiguredEndpointUrls(IEnumerable<KeyValuePair<string, string?>> environment)
    {
        const string Prefix = "Kestrel__Endpoints__";
        const string Suffix = "__Url";
        var urls = environment
            .Where(pair => pair.Key.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
                           && pair.Key.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)
                           && pair.Key.Length > Prefix.Length + Suffix.Length
                           && !string.IsNullOrWhiteSpace(pair.Value))
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Value!.Trim())
            .ToList();
        return urls.Count == 0 ? null : string.Join(';', urls);
    }

    private static IEnumerable<KeyValuePair<string, string?>> EnvironmentVariables() =>
        Environment.GetEnvironmentVariables()
            .Cast<System.Collections.DictionaryEntry>()
            .Select(entry => new KeyValuePair<string, string?>((string)entry.Key, entry.Value as string));

    /// <summary>
    /// The address the container's own listener answers on: the first of <c>URLS</c> (else <c>ASPNETCORE_URLS</c>), else the first of the
    /// <c>HTTP_PORTS</c> list, else Kestrel's default (port 5000) when neither names an address, else port 8080 for an unusable port list. Wildcard hosts (<c>+</c>, <c>*</c>, <c>0.0.0.0</c>, <c>[::]</c>) become <c>localhost</c>; other DNS names stay in the URL, so the Host header (<c>AllowedHosts</c>) and the TLS name match, and the probe connects to loopback instead.
    /// </summary>
    internal static string ResolveBaseUrl(string? urls, string? httpPorts)
    {
        var entry = (urls ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (entry is null)
        {
            // No URL and no port at all (unset or empty) leaves Kestrel without any configured endpoint: it uses its own
            // default. The container image always sets HTTP_PORTS, so this only applies outside it.
            if (string.IsNullOrWhiteSpace(httpPorts))
            {
                return KestrelDefaultUrl;
            }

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
        if (!Uri.TryCreate(resolved, UriKind.Absolute, out var uri))
        {
            return DefaultUrl;
        }

        return resolved;
    }
}
