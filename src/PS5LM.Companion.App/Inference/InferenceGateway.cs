using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

using PS5LM.Companion.Core.Inference;
using PS5LM.Companion.Infrastructure;
using PS5LM.Companion.Infrastructure.Http;

using Yarp.ReverseProxy.Forwarder;

namespace PS5LM.Companion.App.Inference;

/// <summary>The upstream connection pool shared by every forwarded request. Retries and redirects are off on purpose.</summary>
public sealed class InferenceUpstream : IDisposable
{
    private readonly ConsoleDnsCache _dns;

    public InferenceUpstream(ConsoleDnsCache dns)
    {
        _dns = dns;
        // The destination is already a literal, so the native pools are keyed by the verified peer.
        var handler = dns.CreateHandler(TimeSpan.FromMinutes(5));
        handler.UseProxy = false;
        handler.AllowAutoRedirect = false;
        handler.AutomaticDecompression = DecompressionMethods.None;
        handler.UseCookies = false;
        handler.ConnectTimeout = TimeSpan.FromSeconds(10);
        handler.PooledConnectionIdleTimeout = TimeSpan.FromSeconds(5);
        handler.EnableMultipleHttp2Connections = false;
        handler.ActivityHeadersPropagator = null;
        Invoker = new HttpMessageInvoker(handler);
    }

    public HttpMessageInvoker Invoker { get; }

    internal async Task<(Uri Destination, string Authority, IPAddress Peer)?> TargetAsync(InferenceLease lease, CancellationToken token)
    {
        var console = lease.Console;
        var origin = new UriBuilder(Uri.UriSchemeHttp, console.Host, console.Options.LlamaPort).Uri;
        if (!IPAddress.TryParse(lease.PeerAddress ?? console.Host, out var peer))
        {
            peer = await LlamaServerProbe.VerifyDirectAsync(_dns, origin, lease.ObservedModel, token, console.LlamaApiKey);
            if (peer is null)
            {
                return null;
            }
        }

        var authority = new UriBuilder(origin) { Host = origin.IdnHost }.Uri.Authority;
        return (new UriBuilder(origin) { Host = peer.ToString() }.Uri, authority, peer);
    }

    public void Dispose() => Invoker.Dispose();
}

/// <summary>
/// Forwards the request to the console and drops the companion's own credentials on the way,
/// so the access token never reaches the PS5.
/// </summary>
internal sealed class GatewayTransformer(string authority, string? consoleKey = null) : HttpTransformer
{
    public override async ValueTask TransformRequestAsync(HttpContext httpContext, HttpRequestMessage proxyRequest, string destinationPrefix, CancellationToken cancellationToken)
    {
        await base.TransformRequestAsync(httpContext, proxyRequest, destinationPrefix, cancellationToken);
        foreach (var header in httpContext.Request.Headers.Keys)
        {
            if (header.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                || header.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
                || header.Equals("x-api-key", StringComparison.OrdinalIgnoreCase)
                || header.Equals("api-key", StringComparison.OrdinalIgnoreCase)
                || header.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                || header.Equals(InferenceGateway.SessionHeader, StringComparison.OrdinalIgnoreCase)
                || header.Equals("Origin", StringComparison.OrdinalIgnoreCase)
                || header.StartsWith("Sec-Fetch-", StringComparison.OrdinalIgnoreCase))
            {
                proxyRequest.Headers.Remove(header);
            }
        }

        proxyRequest.Headers.Host = authority;
        if (consoleKey is not null)
        {
            proxyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", consoleKey);
        }
    }
}

/// <summary>
/// The OpenAI, Anthropic and System One routes, spread over the consoles that serve the requested model alias.
/// Only request-scoped routes are forwarded; llama-server's admin and slot routes never are.
/// </summary>
internal static class InferenceGateway
{
    internal const string ConsoleHeader = "X-PS5LM-Console";
    internal const string PoolHeader = "X-PS5LM-Pool";
    internal const string AffinityHeader = "X-PS5LM-Affinity";
    internal const string SessionHeader = "X-PS5LM-Session";

    private static readonly string[] ForwardedPaths =
    [
        "/chat/completions",
        "/completions",
        "/responses",
        "/messages",
        "/systemone",
        "/chat/completions/input_tokens",
        "/responses/input_tokens",
        "/messages/count_tokens",
    ];

    public static void MapInferenceGateway(this WebApplication app)
    {
        var group = app.MapGroup("/v1");
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            if (AllowsInferenceRequest(context.Request))
            {
                return await next(invocation);
            }

            await WriteError(context, StatusCodes.Status403Forbidden, "permission_error", "The request origin or host is not allowed.");
            return Results.Empty;
        });
        group.MapGet("/models", ListModels);
        foreach (var path in ForwardedPaths)
        {
            group.MapPost(path, Forward);
        }
    }

    internal static bool AllowsInferenceRequest(HttpRequest request)
    {
        var services = request.HttpContext.RequestServices;
        var options = services.GetRequiredService<IOptions<CompanionOptions>>().Value;
        if (string.IsNullOrWhiteSpace(options.AccessToken))
        {
            // Same-origin alone is not proof of intent on an anonymous LAN listener.
            // Honor explicit host patterns without treating match-all entries as consent.
            var host = request.Host.Host.TrimEnd('.');
            var configured = services.GetRequiredService<IConfiguration>()["AllowedHosts"];
            if (!IsLocalHost(host) && !IsExplicitlyAllowedHost(host, configured))
            {
                return false;
            }
        }

        return IsSameOriginRequest(request);
    }

    private static bool IsExplicitlyAllowedHost(string host, string? configured)
    {
        if (host.Length == 0 || configured is null)
        {
            return false;
        }

        var patterns = configured.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(allowed => allowed.TrimEnd('.'))
            .Where(allowed => allowed is not ("" or "*" or "0.0.0.0" or "[::]"))
            .Select(allowed => new StringSegment(allowed))
            .ToArray();
        return HostString.MatchesAny(host, patterns);
    }

    private static bool IsLocalHost(string host) =>
        host.Length > 0 && (IPAddress.TryParse(host.Trim('[', ']'), out _)
            || !host.Contains('.')
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase));

    private static bool IsSameOriginRequest(HttpRequest request)
    {
        // Same-site can still be a different origin, including another port or a sibling subdomain.
        if (request.Headers.TryGetValue("Sec-Fetch-Site", out var site)
            && (site.Count != 1 || site[0] is not ("same-origin" or "none")))
        {
            return false;
        }

        if (!request.Headers.TryGetValue("Origin", out var origins))
        {
            return true; // Non-browser callers do not send fetch metadata or Origin.
        }

        return origins.Count == 1
            && Uri.TryCreate(origins[0], UriKind.Absolute, out var origin)
            && origin.Scheme is ("http" or "https")
            && origin.UserInfo.Length == 0 && origin.PathAndQuery == "/" && origin.Fragment.Length == 0
            && Uri.TryCreate($"{request.Scheme}://{request.Host.ToUriComponent()}/", UriKind.Absolute, out var companion)
            && origin.Scheme.Equals(companion.Scheme, StringComparison.OrdinalIgnoreCase)
            && origin.IdnHost.Equals(companion.IdnHost, StringComparison.OrdinalIgnoreCase)
            && origin.Port == companion.Port;
    }

    private static IResult ListModels(InferenceRouter router)
    {
        var data = router.Snapshot().Select(pool => new
        {
            id = pool.Alias,
            @object = "model",
            created = 0,
            owned_by = "ps5lm",
            ps5lm = new { replicas = pool.Replicas.Count, ready = pool.EligibleReplicas },
        });
        return Results.Json(new { @object = "list", data });
    }

    private static async Task Forward(
        HttpContext context,
        InferenceRouter router,
        InferenceUpstream upstream,
        IHttpForwarder forwarder,
        IOptions<InferenceOptions> options,
        ILogger<InferenceRouter> logger)
    {
        var settings = options.Value;
        var cancellation = context.RequestAborted;

        var read = await ReadRequestAsync(context, settings.MaxRequestBodyMegabytes * 1024L * 1024L, cancellation);
        if (read.Error is not null)
        {
            await WriteError(context, read.Status, read.ErrorType!, read.Error);
            return;
        }

        var alias = read.Model ?? router.SoleAlias;
        if (alias is null)
        {
            await WriteError(context, StatusCodes.Status400BadRequest, "invalid_request_error", "The request has no 'model' and several models are served.");
            return;
        }

        // Counting tokens generates nothing: it must not move the conversation's remembered console.
        var affinityKey = IsTokenCount(context.Request.Path) ? null : read.AffinityKey;
        var admission = await router.AcquireAsync(alias, cancellation, affinityKey: affinityKey);
        if (admission.Lease is not { } lease)
        {
            var (status, type) = admission.Failure switch
            {
                AdmissionFailure.UnknownModel => (StatusCodes.Status404NotFound, IsAnthropic(context.Request.Path) ? "not_found_error" : "model_not_found"),
                AdmissionFailure.QueueFull => (StatusCodes.Status429TooManyRequests, "rate_limit_error"),
                _ => (StatusCodes.Status503ServiceUnavailable, "overloaded_error"),
            };
            if (status is StatusCodes.Status429TooManyRequests or StatusCodes.Status503ServiceUnavailable)
            {
                context.Response.Headers.RetryAfter = settings.QueueTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            await WriteError(context, status, type, admission.Message ?? "No console is available.");
            return;
        }

        try
        {
            var console = lease.Console;
            if (await upstream.TargetAsync(lease, cancellation) is not { } target)
            {
                await WriteError(context, StatusCodes.Status503ServiceUnavailable, "overloaded_error", "The serving peer could not be verified.");
                return;
            }

            var destination = target.Destination.ToString();
            context.Response.Headers[ConsoleHeader] = console.Id;
            if (admission.Pool is { } poolAlias)
            {
                context.Response.Headers[PoolHeader] = poolAlias;
            }

            if (admission.Affinity != AffinityOutcome.None)
            {
                context.Response.Headers[AffinityHeader] = admission.Affinity.ToString().ToLowerInvariant();
            }


            var error = await forwarder.SendAsync(
                context,
                destination,
                upstream.Invoker,
                new ForwarderRequestConfig
                {
                    ActivityTimeout = TimeSpan.FromSeconds(settings.UpstreamTimeoutSeconds),
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                    AllowResponseBuffering = false,
                },
                new GatewayTransformer(target.Authority, console.LlamaApiKey?.Get(target.Peer)));

            if (error != ForwarderError.None && !cancellation.IsCancellationRequested)
            {
                logger.LogWarning("Forwarding to console {Console} failed: {Error}", console.Id, error);
                if (!context.Response.HasStarted)
                {
                    await WriteError(context, context.Response.StatusCode, "api_error", $"The console '{console.Id}' failed to answer ({error}).");
                }
            }
        }
        finally
        {
            lease.Release();
        }
    }

    private static bool IsTokenCount(PathString path) =>
        path.Value is { } value
        && (value.EndsWith("/input_tokens", StringComparison.OrdinalIgnoreCase) || value.EndsWith("/count_tokens", StringComparison.OrdinalIgnoreCase));

    private readonly record struct ModelRead(string? Model, int Status, string? ErrorType, string? Error, string? AffinityKey = null);

    /// <summary>
    /// Identifies the conversation a request belongs to, so its turns reach the console that holds the prompt cache.
    /// An explicit header wins, then the client's own cache or user id, then a hash of the conversation start
    /// (system prompt and first user message), which stays the same for every turn of an agent session.
    /// </summary>
    internal static string? AffinityKeyOf(IHeaderDictionary headers, JsonElement root)
    {
        if (headers.TryGetValue(SessionHeader, out var session) && session.ToString().Trim() is { Length: > 0 } header)
        {
            return "h:" + Truncate(header);
        }

        if (root.TryGetProperty("prompt_cache_key", out var cacheKey) && cacheKey.ValueKind == JsonValueKind.String
            && cacheKey.GetString()?.Trim() is { Length: > 0 } cache)
        {
            return "p:" + Truncate(cache);
        }

        if (root.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object
            && metadata.TryGetProperty("user_id", out var userId) && userId.ValueKind == JsonValueKind.String
            && userId.GetString()?.Trim() is { Length: > 0 } user)
        {
            return "u:" + Truncate(user);
        }

        return ConversationStartHash(root);
    }

    private static string Truncate(string value) => value.Length <= 200 ? value : value[..200];

    private static string? ConversationStartHash(JsonElement root)
    {
        var parts = new List<string>();
        foreach (var name in new[] { "system", "instructions" })
        {
            if (root.TryGetProperty(name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                parts.Add(value.GetRawText());
            }
        }

        var sawUser = false;
        foreach (var name in new[] { "messages", "input" })
        {
            if (!root.TryGetProperty(name, out var items))
            {
                continue;
            }

            if (items.ValueKind == JsonValueKind.String)
            {
                parts.Add(items.GetRawText());
                sawUser = true;
                break;
            }

            if (items.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in items.EnumerateArray())
            {
                var role = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String
                    ? r.GetString()
                    : null;
                if (role is "system" or "developer" or "user")
                {
                    parts.Add(item.GetRawText());
                }

                if (role == "user")
                {
                    sawUser = true;
                    break;
                }
            }

            break;
        }

        if (!sawUser)
        {
            return null;
        }

        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', parts)));
        return "c:" + Convert.ToHexString(hash);
    }

    /// <summary>Finds the top-level <c>model</c> string and the conversation key without consuming the body the forwarder will send on.</summary>
    private static async Task<ModelRead> ReadRequestAsync(HttpContext context, long limit, CancellationToken cancellationToken)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = limit;
        }

        context.Request.EnableBuffering(bufferThreshold: 1024 * 1024, bufferLimit: limit);
        try
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellationToken);
            context.Request.Body.Position = 0;
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new(null, StatusCodes.Status400BadRequest, "invalid_request_error", "The request body must be a JSON object.");
            }

            if (document.RootElement.TryGetProperty("model", out var model))
            {
                return model.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(model.GetString())
                    ? new(model.GetString()!.Trim(), 0, null, null, AffinityKeyOf(context.Request.Headers, document.RootElement))
                    : new(null, StatusCodes.Status400BadRequest, "invalid_request_error", "'model' must be a non-empty string.");
            }

            return new(null, 0, null, null, AffinityKeyOf(context.Request.Headers, document.RootElement));
        }
        catch (JsonException)
        {
            return new(null, StatusCodes.Status400BadRequest, "invalid_request_error", "The request body is not valid JSON.");
        }
        catch (BadHttpRequestException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Only the body limit is "too large"; a malformed or stalled request keeps the status Kestrel chose (400, 408, ...).
            return ex.StatusCode == StatusCodes.Status413PayloadTooLarge
                ? new(null, StatusCodes.Status413PayloadTooLarge, "invalid_request_error", "The request body is too large.")
                : new(null, ex.StatusCode, "invalid_request_error", ex.StatusCode == StatusCodes.Status408RequestTimeout ? "The request body was not received in time." : "The request is malformed.");
        }
        catch (IOException) when (!cancellationToken.IsCancellationRequested)
        {
            // Buffering past the limit surfaces as an IOException.
            return new(null, StatusCodes.Status413PayloadTooLarge, "invalid_request_error", "The request body is too large.");
        }
    }

    /// <summary>Errors in the shape each API family expects, so SDKs can parse them.</summary>
    internal static async Task WriteError(HttpContext context, int status, string type, string message, string? code = null)
    {
        context.Response.StatusCode = status;
        object body = IsAnthropic(context.Request.Path)
            ? new { type = "error", error = new { type, message } }
            : new { error = new { message, type, code = code ?? type } };
        try
        {
            await context.Response.WriteAsJsonAsync(body, context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client left before the error could be written.
        }
    }

    /// <summary>The Anthropic Messages routes, which expect <c>{"type":"error","error":{...}}</c>. Routing ignores case, so this does too.</summary>
    internal static bool IsAnthropic(PathString path) =>
        path.StartsWithSegments("/v1/messages", StringComparison.OrdinalIgnoreCase);
}
