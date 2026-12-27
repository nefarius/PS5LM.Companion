using System.Net;

using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Domain;

using Refit;

namespace PS5LM.Companion.Infrastructure.Http;

/// <summary>
/// Probes llama-server. Connection refusal is the expected answer before a model is loaded, so every
/// transport failure maps to <see cref="LlamaServerState.Closed"/> instead of an error.
/// </summary>
public sealed class LlamaServerProbe(
    ILlamaServerApi api,
    TimeProvider? time = null,
    ConsoleDnsCache? dns = null,
    Uri? origin = null,
    ILlamaApiKeySource? keys = null) : ILlamaServerProbe
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Verify proxy-reported readiness on the direct inference route before sending any request body.</summary>
    public static async Task<IPAddress?> VerifyDirectAsync(ConsoleDnsCache dns, Uri origin, string? model, CancellationToken token, ILlamaApiKeySource? keys = null)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        var direct = await ProbeDirectAsync(dns, origin, keys, TimeProvider.System, token);
        return direct.State == LlamaServerState.Serving && direct.LoadedModel == model
            && IPAddress.TryParse(direct.PeerAddress, out var address) ? address : null;
    }

    private static async Task<LlamaProbeResult> ProbeDirectAsync(
        ConsoleDnsCache dns, Uri origin, ILlamaApiKeySource? keys, TimeProvider time, CancellationToken token)
    {
        // The socket that first answers chooses the peer. Neither a subsequent request nor the FTP
        // reader can switch addresses, even if DNS expires or another address starts responding.
        using var pin = dns.HoldHost(origin.IdnHost);
        using var client = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = (context, cancellation) =>
                pin.Matches(context.DnsEndPoint.Host) && context.DnsEndPoint.Port == origin.Port
                    ? dns.ConnectAsync(context, cancellation, pin)
                    : throw new IOException("Unexpected endpoint for a direct console probe."),
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            ActivityHeadersPropagator = null,
        }) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(3) };
        var probe = new LlamaServerProbe(RestService.For<ILlamaServerApi>(client), time, keys: keys);
        return await probe.ProbeAsync(pin, token);
    }

    public async Task<LlamaProbeResult> ProbeAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await ProbeAsync(null, cancellationToken);
        }
        catch (DirectAuthenticationRequiredException) when (dns is not null && origin is not null)
        {
            // A 401 on the ordinary pipeline may have come through a proxy or redirect. It
            // only triggers a direct check; it never triggers credential discovery by itself.
            return await ProbeDirectAsync(dns, origin, keys, _time, cancellationToken);
        }
    }

    private async Task<LlamaProbeResult> ProbeAsync(ConsoleDnsCache.HostPin? pin, CancellationToken cancellationToken)
    {
        try
        {
            // The counters are read at some point after the request is sent, so its start is a safe lower bound.
            var observedAt = _time.GetUtcNow();
            using var metrics = await FetchAsync<string>(api.GetMetricsAsync, pin, cancellationToken);

            // Refit reports a transport failure (refused, unreachable) as a response without a status code.
            if (metrics.Error is not null and not ApiException || metrics.StatusCode is null)
            {
                // An aborted probe is not a closed server.
                cancellationToken.ThrowIfCancellationRequested();
                return LlamaProbeResult.Closed;
            }

            if (metrics.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                return new LlamaProbeResult(LlamaServerState.Loading, null, null);
            }

            if (!metrics.IsSuccessStatusCode)
            {
                // llama-server answers 404 (or 501) when metrics are not enabled: serving, without telemetry. Any other
                // status (401, 403, 500, ...) is something else on that port, or a server that is failing: not a model to use.
                return metrics.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented
                    ? await ServingAsync(metrics, null, null, pin, cancellationToken)
                    : LlamaProbeResult.Closed;
            }

            // While the model loads the server can answer 200 without llama.cpp counters; that is not "ready" yet.
            if (metrics.Content?.Contains("tokens_predicted_total", StringComparison.Ordinal) != true)
            {
                return new LlamaProbeResult(LlamaServerState.Loading, null, null);
            }

            return await ServingAsync(metrics, metrics.Content, observedAt, pin, cancellationToken);
        }
        catch (Exception ex) when (IsProbeFailure(ex, cancellationToken))
        {
            // Refused, unreachable or timed out. Polly's TimeoutRejectedException does not derive from
            // OperationCanceledException, so it is caught here; a cancelled probe still propagates.
            return LlamaProbeResult.Closed;
        }
    }

    private async Task<LlamaProbeResult> ServingAsync(
        IApiResponse<string> metrics, string? text, DateTimeOffset? observedAt, ConsoleDnsCache.HostPin? pin, CancellationToken cancellationToken)
    {
        var serving = new LlamaProbeResult(LlamaServerState.Serving, text, null, observedAt);
        try
        {
            using var models = await FetchAsync<ModelListResponse>(api.GetModelsAsync, pin, cancellationToken);
            var ready = PeerOf(metrics.RequestMessage);
            var peer = PeerOf(models.RequestMessage);
            return serving with
            {
                LoadedModel = models.IsSuccessStatusCode ? models.Content?.Data?.FirstOrDefault()?.Id : null,
                PeerAddress = pin is null ? (ready == peer ? peer : string.Empty) : DirectPeer(pin)?.ToString(),
            };
        }
        catch (Exception ex) when (IsProbeFailure(ex, cancellationToken))
        {
            return serving;
        }
    }

    private async Task<IApiResponse<T>> FetchAsync<T>(
        Func<CancellationToken, string?, Task<IApiResponse<T>>> get, ConsoleDnsCache.HostPin? pin, CancellationToken token)
    {
        var sent = DirectPeer(pin) is { } known ? keys?.Get(known) : null;
        var response = await get(token, Authorization(sent));
        if (response.StatusCode != HttpStatusCode.Unauthorized || keys is null)
        {
            return response;
        }

        if (pin is null)
        {
            if (dns is not null && origin is not null)
            {
                response.Dispose();
                throw new DirectAuthenticationRequiredException();
            }

            return response;
        }

        if (DirectPeer(pin) is not { } peer)
        {
            return response;
        }

        // The first GET may have chosen the peer, so it could not safely send a cached key.
        if (sent is null && keys.Get(peer) is { } cached)
        {
            response.Dispose();
            sent = cached;
            response = await get(token, Authorization(sent));
            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                return response;
            }
        }

        string? fresh;
        try
        {
            fresh = await keys.RefreshAfterUnauthorizedAsync(peer, sent, token);
        }
        catch
        {
            response.Dispose();
            throw;
        }

        if (fresh is null)
        {
            return response;
        }

        response.Dispose();
        return await get(token, Authorization(fresh));
    }

    private static string? Authorization(string? key) => key is null ? null : "Bearer " + key;

    private static IPAddress? DirectPeer(ConsoleDnsCache.HostPin? pin) => pin is { Indirect: false } ? pin.Address : null;

    private static bool IsProbeFailure(Exception ex, CancellationToken token) =>
        ex is not DirectAuthenticationRequiredException && (ex is not OperationCanceledException || !token.IsCancellationRequested);

    private sealed class DirectAuthenticationRequiredException : Exception { }

    private static string? PeerOf(HttpRequestMessage? request) =>
        request?.Options.TryGetValue(RetiringHandler.Peer, out var peer) == true ? peer : null;
}
